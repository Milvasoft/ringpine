using System.Text.Json;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Alerts;

/// <summary>
/// Kuralları düzenli çalıştırır. Sunucu birden fazlaysa log kurallarına yalnızca kirayı alan bakar;
/// kendi kuyruğuna ve veritabanı bağlantısına ise her sunucu bakar.
/// </summary>
public sealed class AlertWorker(MetaStore meta, ClickHouse ch, Usage usage, Notices notices, Issues issues, Duty duty, Ai.AiAlerts ai, Hosts.HostWatch hosts, Bootstrap boot, IngestStats stats, DiskQueue queue, Settings settings, ILogger<AlertWorker> log) : BackgroundService
{
    private readonly MetaStore _meta = meta;
    private readonly ClickHouse _ch = ch;
    private readonly Usage _usage = usage;
    private readonly Notices _notices = notices;
    private readonly Issues _issues = issues;
    private readonly Duty _duty = duty;
    private readonly Ai.AiAlerts _ai = ai;
    private readonly Hosts.HostWatch _hosts = hosts;
    private readonly Bootstrap _boot = boot;
    private readonly IngestStats _stats = stats;
    private readonly DiskQueue _queue = queue;
    private readonly Settings _s = settings;
    private readonly ILogger<AlertWorker> _log = log;
    private readonly HashSet<string> _trouble = [];
    /// <summary>Bakımda başladığı için gönderilmemiş sorunlar; bakım bitince sürüyorsa söylenir.</summary>
    private readonly HashSet<string> _quiet = [];
    private bool _recalled;
    private DateTime? _downSince, _awaySince;
    private long _rejected;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (!_meta.Ready) await Task.Delay(1000, stop);
            // Yeniden başlatmada kuyruk ve bağlantı oturmadan karar verilmez
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(20, _s.AlertSeconds)), stop);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Server();
                    if (_boot.Works)
                    {
                        await _notices.Flush();
                        if (_s.Queries && await _meta.Lease("alerts", TimeSpan.FromSeconds(_s.AlertSeconds * 3 + 10), stop)) await Rules(stop);
                    }
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ClickHouseException or HttpRequestException or TaskCanceledException or JsonException) { _log.LogWarning("Alert check failed, will retry: {Error}", e.Message.Split('\n')[0]); }
                await Task.Delay(TimeSpan.FromSeconds(_s.AlertSeconds), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task Rules(CancellationToken ct)
    {
        var states = await _notices.States(ct);
        var back = await _issues.Reopen(ct);
        foreach (var r in _meta.Rules.Where(r => r.Enabled && !r.Muted && r.Kind == "new_error"))
            foreach (var g in back.Where(b => r.Scope.Allows(b.Issue.Project, b.Issue.Service)).GroupBy(b => (b.Issue.Project, b.Issue.Service)))
                await Tell(r, "event", new(r.Name, "regressed", g.Key.Service, Patterns: [.. g.Select(b => b.Pattern)], Project: g.Key.Project));
        foreach (var r in _meta.Rules.Where(r => r.Enabled && !r.Muted && r.Kind != "system"))
        {
            try
            {
                if (r.Kind == "new_error") await NewErrors(r, ct);
                else if (r.Kind == "anomaly") { if (await Monitors.Anomalies.Check(_ch, r, states.GetValueOrDefault(r.Id).Status == "firing", ct) is { } odd) await Tell(r, odd.Bad ? "firing" : "resolved", odd.Data); }
                else if (r.Kind == "host") foreach (var (status, data) in await _hosts.Check(r, ct)) await Tell(r, status, data);
                else await Threshold(r, states.GetValueOrDefault(r.Id).Status == "firing", ct);
            }
            // Bozuk ya da ağır tek kural diğerlerini durdurmaz
            catch (Exception e) when (e is QuerySyntaxException || e is ClickHouseException { TimedOut: true } or ClickHouseException { OutOfMemory: true }) { _log.LogWarning("Rule {Rule} could not be checked: {Error}", r.Name, e.Message.Split('\n')[0]); }
        }
    }

    private async Task NewErrors(Rule r, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        // Geç gelen loglar için pencere kontrol aralığından uzundur; tekrarı _told eler
        var from = now.AddMinutes(-15);
        var (rows, _) = await _issues.WithoutIgnored((await new LogQueries(_ch, r.Scope).Patterns(from, now, from.AddMinutes(-15), from, null, r.Env, "error", 200, "first", ct)).Where(p => Num(p, "is_new") > 0).ToList(), ct);
        if (rows.Count == 0) return;
        var told = await _notices.Told(r.Id, now.AddHours(-2), ct);
        foreach (var g in rows.Where(p => !told.Contains($"{Str(p, "project")}|{Str(p, "env")}|{Str(p, "service")}|{Str(p, "pattern_id")}")).GroupBy(p => (Project: Str(p, "project"), Service: Str(p, "service"), Env: Str(p, "env"))))
            await Tell(r, "event", new(r.Name, r.Kind, g.Key.Service, g.Key.Env, Minutes: 15, From: from, To: now,
                Patterns: [.. g.Select(p => new NoticePattern(Str(p, "pattern_id"), Str(p, "template"), (long)Num(p, "count"), Str(p, "first_version"), Str(p, "exception_type")))], Project: g.Key.Project));
    }

    private async Task Threshold(Rule r, bool firing, CancellationToken ct)
    {
        // Yazılmayı bekleyen satırlar "az geldi" sayılmasın
        var to = DateTime.UtcNow.AddMilliseconds(r.Kind.EndsWith("below", StringComparison.Ordinal) ? -_s.FlushQuietMs : 0);
        var from = to.AddMinutes(-r.Minutes);
        if (r.Measure is { } m)
        {
            // Ölçüm hiç gelmediyse karar verilmez, önceki durum sürer
            if (await new Measures(_ch, r.Scope).Value(m, from, to, ct) is not { } v) return;
            var over = r.Kind == "metric_above" ? v > r.Threshold : v < r.Threshold;
            if (over != firing) await Tell(r, over ? "firing" : "resolved", new(r.Name, r.Kind, r.Service, Project: r.Project ?? "*", Count: Math.Round(v, 3), Threshold: r.Threshold, Minutes: r.Minutes, From: from, To: to, Metric: m.Source == "duration" ? "" : m.Metric, Agg: m.Agg, Unit: await new Measures(_ch, r.Scope).Unit(m, ct)));
            return;
        }

        var (n, sample) = await new LogQueries(_ch, r.Scope).Count(r.Query, from, to, ct);
        var bad = r.Kind == "above" ? n > r.Threshold : n < r.Threshold;
        if (bad == firing) return;
        await Tell(r, bad ? "firing" : "resolved", new(r.Name, r.Kind, r.Service, Project: r.Project ?? "*", Query: r.Query, Count: n, Threshold: r.Threshold, Minutes: r.Minutes, Sample: sample.Length > 300 ? sample[..300] + "…" : sample, From: from, To: to));
    }

    private async Task Server()
    {
        if (_meta.Rules.FirstOrDefault(r => r.Kind == "system" && r.Enabled && !r.Muted) is not { } rule) { _trouble.Clear(); _quiet.Clear(); _recalled = false; return; }
        if (!_recalled && _boot.Works)
        {
            // Yeniden başlatmadan ya da kural kapatılmadan önce açılmış sorun unutulursa kapanışı hiç gitmezdi
            foreach (var (problem, silenced) in await _notices.Open(rule.Id, Environment.MachineName, default)) { _trouble.Add(problem); if (silenced) _quiet.Add(problem); }
            _recalled = true;
        }

        var now = DateTime.UtcNow;
        _downSince = _boot.DatabaseUp ? null : _downSince ?? now;
        await Switch("database", _downSince is { } d && now - d > TimeSpan.FromMinutes(1), _stats.LastShipError.Split('\n')[0]);
        if (_boot.Works && _s.Queries && _meta.Retention.DiskPercent is > 0 and var limit)
        {
            // Her sunucu değil, kirayı alan haber verir; veritabanı diski ortaktır
            var full = (await RetentionEndpoints.Disks(_ch, default)).Select(d => (d.Host, Used: d.Total > 0 ? 100 - 100 * d.Free / d.Total : 0)).MaxBy(d => d.Used);
            if (_trouble.Contains("disk") || full.Used >= limit) if (await _meta.Lease("disk", TimeSpan.FromSeconds(_s.AlertSeconds * 3 + 10), default)) await Switch("disk", full.Used >= (_trouble.Contains("disk") ? limit - 3 : limit), $"{full.Used:0}%");
        }

        // Kopya kapalıyken ya da iki kopyadan biri gerideyken her şey çalışır; bu yüzden ayrıca haber verilir. Kısa kesinti sayılmaz.
        var away = _ch.Cluster ? _ch.Hosts.Where(_ch.Away).ToArray() : [];
        _awaySince = away.Length == 0 ? null : _awaySince ?? now;
        if (_boot.Works && (_trouble.Contains("replica") || _awaySince is { } a && now - a > TimeSpan.FromMinutes(1)) && await _meta.Lease("replica", TimeSpan.FromSeconds(_s.AlertSeconds * 3 + 10), default)) await Switch("replica", away.Length > 0, string.Join(", ", away.Select(h => h.Name)));

        if (!_s.Ingests) return;
        var share = _queue.Bytes / (double)_s.QueueMaxBytes;
        await Switch("queue", _queue.Full(0) is not null || share > (_trouble.Contains("queue") ? 0.6 : 0.8), $"{share:P0}");
        var rejected = Interlocked.Read(ref _stats.RejectedByDb);
        if (rejected > _rejected) await Tell(rule, "event", new(rule.Name, "system", Problem: "rejected", Host: Environment.MachineName, Count: rejected - _rejected, Detail: _stats.LastShipError.Split('\n')[0]));
        _rejected = rejected;
        while (_usage.Full.TryDequeue(out var q)) await Tell(rule, "event", new(rule.Name, "system", Problem: "quota", Detail: q.Key.Name, Threshold: q.Limit == "day" ? q.Key.DailyMb : q.Key.PerMinute, Query: q.Limit));

        async Task Switch(string problem, bool bad, string detail)
        {
            var data = new NoticeData(rule.Name, "system", Problem: problem, Host: Environment.MachineName, Detail: detail.Length > 300 ? detail[..300] : detail);
            if (bad == _trouble.Contains(problem) && !(bad && _quiet.Contains(problem) && await _duty.Silent(rule, data) is null)) return;
            if (bad) _trouble.Add(problem); else _trouble.Remove(problem);
            if (await Tell(rule, bad ? "firing" : "resolved", data) && bad) _quiet.Add(problem); else _quiet.Remove(problem);
        }
    }

    /// <summary>Başka bir işin tek seferlik sorunu; "sunucu sorunu" kuralı açıksa bildirilir.</summary>
    public async Task Trouble(string problem, string detail)
    {
        if (_meta.Rules.FirstOrDefault(r => r.Kind == "system" && r.Enabled && !r.Muted) is { } rule) await Tell(rule, "event", new(rule.Name, "system", Problem: problem, Host: Environment.MachineName, Detail: detail));
    }

    /// <returns>Bakım zamanında kaldığı için gönderilmediyse true.</returns>
    private async Task<bool> Tell(Rule r, string status, NoticeData data)
    {
        var n = new Notice(Guid.NewGuid().ToString("N"), DateTime.UtcNow, r.Id, r.Kind == "system" ? "system" : "alert", status, data with { Channels = [.. _meta.Channels.Where(c => c.Enabled && r.Channels.Contains(c.Id)).Select(c => c.Name)] });
        var silent = await _duty.Tell(r, await _ai.Explain(n));
        _log.LogInformation("Alert {Rule}: {Status}{Note}", r.Name, status, silent ? " (maintenance, not sent)" : "");
        return silent;
    }
}
