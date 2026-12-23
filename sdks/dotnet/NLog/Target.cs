using System.Diagnostics;
using NLog;
using NLog.Common;
using NLog.Config;
using NLog.Targets;

namespace LogClient.NLogTarget;

/// <summary>NLog target. LogManager.Shutdown() sends the last lines.</summary>
[Target("Ringpine")]
public sealed class ServerTarget : TargetWithContext
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private LogSender? _sender;
    private LogSenderOptions _options = new();
    private long _late;

    [RequiredParameter] public string Url { get; set; } = "";
    [RequiredParameter] public string Key { get; set; } = "";
    public string? Service { get; set; }
    public string? Env { get; set; }
    public string? Version { get; set; }
    public string? Commit { get; set; }

    public ServerTarget() { IncludeEventProperties = true; }

    protected override void InitializeTarget()
    {
        base.InitializeTarget();
        _sender = new LogSender(_options = new() { CloseTimeout = Wait, Url = Url, Key = Key, Service = Service, Env = Env, Version = Version, Commit = Commit });
    }

    protected override void CloseTarget()
    {
        // Shutdown() flushes and then closes: the waiting time is not spent twice.
        var late = Interlocked.Read(ref _late);
        if (late != 0 && Stopwatch.GetTimestamp() - late < Stopwatch.Frequency) _options.CloseTimeout = TimeSpan.FromMilliseconds(200);
        _sender?.Dispose();
        _sender = null;
        base.CloseTarget();
    }

    protected override void FlushAsync(AsyncContinuation done) => (_sender?.FlushAsync(Wait) ?? Task.FromResult(true)).ContinueWith(t => { Interlocked.Exchange(ref _late, t.Result ? 0 : Stopwatch.GetTimestamp()); done(null); });

    protected override void Write(LogEventInfo e)
    {
        var n = e.Level.Ordinal;
        var r = new LogRecord { Time = e.TimeStamp, Level = n switch { 0 => "trace", 1 => "debug", 2 => "info", 3 => "warn", 4 => "error", _ => "fatal" }, Message = e.FormattedMessage, Exception = e.Exception?.ToString(), Logger = e.LoggerName };
        // "{OrderId}" is a template; "{0}" is only a format string and still groups lines well.
        if (e.Parameters is { Length: > 0 }) r.Template = e.Message;
        foreach (var p in GetAllProperties(e)) r.Attributes.Add(new(p.Key, p.Value));
        _sender?.Send(r);
    }
}
