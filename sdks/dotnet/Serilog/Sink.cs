using LogClient;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;

namespace Serilog;

public static class LoggerConfigurationExtensions
{
    /// <summary>Sends log events to the server at <paramref name="url"/>. Call Log.CloseAndFlush() when the application ends.</summary>
    public static LoggerConfiguration Ringpine(this LoggerSinkConfiguration sinks, string url, string key, string? service = null, string? env = null, string? version = null, string? commit = null, LogEventLevel restrictedToMinimumLevel = LogEventLevel.Verbose, LoggingLevelSwitch? levelSwitch = null) =>
        sinks.Ringpine(new LogSenderOptions { Url = url, Key = key, Service = service, Env = env, Version = version, Commit = commit }, restrictedToMinimumLevel, levelSwitch);

    public static LoggerConfiguration Ringpine(this LoggerSinkConfiguration sinks, LogSenderOptions options, LogEventLevel restrictedToMinimumLevel = LogEventLevel.Verbose, LoggingLevelSwitch? levelSwitch = null) =>
        sinks.Sink(new ServerSink(new LogSender(options)), restrictedToMinimumLevel, levelSwitch);
}

internal sealed class ServerSink(LogSender sender) : ILogEventSink, IDisposable
{
    private readonly LogSender _sender = sender;

    public void Emit(LogEvent e)
    {
        var r = new LogRecord { Time = e.Timestamp, Level = e.Level switch { LogEventLevel.Verbose => "trace", LogEventLevel.Debug => "debug", LogEventLevel.Information => "info", LogEventLevel.Warning => "warn", LogEventLevel.Error => "error", _ => "fatal" }, Template = e.MessageTemplate.Text, Message = e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture), Exception = e.Exception?.ToString(), TraceId = e.TraceId?.ToHexString(), SpanId = e.SpanId?.ToHexString() };
        foreach (var p in e.Properties) if (p.Key == "SourceContext" && p.Value is ScalarValue { Value: string s }) r.Logger = s; else r.Attributes.Add(new(p.Key, Plain(p.Value)));
        _sender.Send(r);
    }

    public void Dispose() => _sender.Dispose();

    private static object? Plain(LogEventPropertyValue v) => v switch
    {
        ScalarValue s => s.Value,
        SequenceValue s => s.Elements.Select(Plain).ToList(),
        StructureValue s => s.Properties.Select(p => new KeyValuePair<string, object?>(p.Name, Plain(p.Value))).ToList(),
        DictionaryValue d => d.Elements.Select(p => new KeyValuePair<string, object?>(p.Key.Value?.ToString() ?? "", Plain(p.Value))).ToList(),
        _ => v.ToString(),
    };
}
