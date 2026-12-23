using LogClient;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Extensions.Logging;

public static class ServerLoggingExtensions
{
    /// <summary>Sends ILogger output to the server at <paramref name="url"/>. The last lines are sent when the host is disposed.</summary>
    public static ILoggingBuilder AddRingpine(this ILoggingBuilder builder, string url, string key, string? service = null, string? env = null, string? version = null, string? commit = null) =>
        builder.AddRingpine(new LogSenderOptions { Url = url, Key = key, Service = service, Env = env, Version = version, Commit = commit });

    public static ILoggingBuilder AddRingpine(this ILoggingBuilder builder, LogSenderOptions options)
    {
        // A factory registration: the container then disposes the provider, which sends the last lines.
        builder.Services.AddSingleton<ILoggerProvider>(_ => new ServerLoggerProvider(new LogSender(options)));
        return builder;
    }
}

[ProviderAlias("LogServer")]
internal sealed class ServerLoggerProvider(LogSender sender) : ILoggerProvider, ISupportExternalScope
{
    private readonly LogSender _sender = sender;
    private IExternalScopeProvider? _scopes;

    public ILogger CreateLogger(string categoryName) => new ServerLogger(this, categoryName);
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
    public void Dispose() => _sender.Dispose();

    private sealed class ServerLogger(ServerLoggerProvider owner, string category) : ILogger
    {
        private readonly ServerLoggerProvider _owner = owner;
        private readonly string _category = category;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _owner._scopes?.Push(state);
        // The HTTP client of the sender logs too; sending those lines would create new ones forever.
        public bool IsEnabled(LogLevel level) => level != LogLevel.None && !(_category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal) && _category.Contains("LogSender"));

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var r = new LogRecord { Level = level switch { LogLevel.Trace => "trace", LogLevel.Debug => "debug", LogLevel.Information => "info", LogLevel.Warning => "warn", LogLevel.Error => "error", _ => "fatal" }, Message = formatter(state, exception), Exception = exception?.ToString(), Logger = _category };
            if (eventId.Id != 0) r.Attributes.Add(new("EventId", eventId.Id));
            if (state is IEnumerable<KeyValuePair<string, object?>> values) foreach (var v in values) if (v.Key == "{OriginalFormat}") r.Template = v.Value?.ToString(); else r.Attributes.Add(new(v.Key.TrimStart('@', '$'), v.Value));
            _owner._scopes?.ForEachScope((scope, to) =>
            {
                if (scope is not IEnumerable<KeyValuePair<string, object?>> pairs) return;
                foreach (var p in pairs) if (p.Key is not ("{OriginalFormat}" or "TraceId" or "SpanId" or "ParentId") && !to.Attributes.Exists(a => a.Key == p.Key)) to.Attributes.Add(p);
            }, r);
            _owner._sender.Send(r);
        }
    }
}
