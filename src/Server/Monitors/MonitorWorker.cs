using System.Collections.Concurrent;
using System.Text.Json;
using LogServer.Alerts;
using LogServer.Ingest;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Monitors;

/// <summary>
/// Yoklamaları yapar, işlerin zamanında haber verip vermediğine ve hedeflerin bütçesine bakar. Birden çok sunucu varsa yalnızca kirayı alan çalışır,
/// kira kaybedilince bellekteki her şey atılır; yenisi durumu tablolardan kurar.
/// </summary>
public sealed class MonitorWorker(Watches watches, CheckStore store, SloMath slo, MetaStore meta, ClickHouse ch, Duty duty, Pipeline pipeline, Bootstrap boot, Settings settings, Access.Protector protector, ILogger<MonitorWorker> log) : BackgroundService
{
    private readonly Watches _watches = watches;
    private readonly CheckStore _store = store;
    private readonly SloMath _slo = slo;
    private readonly MetaStore _meta = meta;
    private readonly ClickHouse _ch = ch;
    private readonly Duty _duty = duty;
    private readonly Pipeline _pipeline = pipeline;
    private readonly Bootstrap _boot = boot;
    private readonly Settings _s = settings;
    private readonly Access.Protector _protector = protector;
    private readonly ILogger<MonitorWorker> _log = log;

    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(45);
    private readonly SemaphoreSlim _slots = new(128, 128);
    private readonly ConcurrentDictionary<string, bool> _busy = [];
    private readonly ConcurrentQueue<(Watch W, DateTime Ts, Outcome O)> _done = [];
    private readonly Dictionary<string, (DateTime At, Target T)> _next = [];
    private Dictionary<string, Beat>? _beats;
    /// <summary>Açık uyarılar ve açılış nedenleri.</summary>
    private Dictionary<string, string>? _firing;
    /// <summary>Bakım zamanında açıldığı için gönderilmemiş olanlar; bakım bitince sürüyorsa gönderilir.</summary>
    private readonly HashSet<string> _quiet = [];
    /// <summary>Bu turda daha bakılmamış hedefler.</summary>
    private readonly Queue<string> _goals = [];
    /// <summary>Tanım yok, açık kalmış uyarı da yok.</summary>
    private bool _idle;
    private DateTime _held, _seen, _beatAt, _sloAt;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (!_meta.Ready) await Task.Delay(1000, stop);
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, _s.AlertSeconds)), stop);
            while (!stop.IsCancellationRequested)
            {
                try { if (_boot.Works) await Once(stop); }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ClickHouseException or HttpRequestException or TaskCanceledException or JsonException) { _log.LogWarning("Monitors could not be checked, will retry: {Error}", e.Message.Split('\n')[0]); }
                // Beklenmeyen hata da burada kalır: dışarı çıkarsa sunucunun tamamı durur
                catch (Exception e) when (!stop.IsCancellationRequested) { _log.LogError(e, "Monitors could not be checked, will retry"); }
                if (_held < DateTime.UtcNow) Forget();
                await Task.Delay(1000, stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    internal async Task Once(CancellationToken ct) { if (await Mine(ct)) await Tick(ct); }

    private void Forget() { (_beats, _firing) = (null, null); _next.Clear(); _done.Clear(); _quiet.Clear(); _goals.Clear(); _slo.Forget(); }

    /// <summary>Kira her turda değil, bitmesine yaklaşınca yenilenir. Süresi dolan kirayla iş yapılmaz: başka sunucu almış olabilir.</summary>
    private async Task<bool> Mine(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_held > now.AddSeconds(25)) return true;
        // Tanım yokken kira da istenmez: özelliği kullanmayan kurulumda hiçbir şey yazılmaz
        await _watches.Fresh(5, ct);
        if (_watches.All.Count > 0 || _watches.Slos.Count > 0) _idle = false;
        else
        {
            // Sonuncusu silinirken uyarısı açık olabilir; onu kapatmak için bir kez daha bakılır
            _idle = _idle || _firing is { Count: 0 } || _firing is null && (await Open(ct)).Count == 0;
            if (_idle) return false;
        }

        _held = await _meta.Lease("monitors", Hold, ct) ? now + Hold : default;
        return _held > now;
    }

    private Task<List<JsonElement>> Open(CancellationToken ct) => _ch.Query($"SELECT rule, argMax(status, ts) AS s, argMax(JSONExtractString(data, 'problem'), ts) AS p, argMax(JSONExtractString(data, 'silenced'), ts) AS q FROM {_ch.Db}.notices WHERE match(rule, '^(mon|cert|slo):') GROUP BY rule HAVING s = 'firing'", null, ct);

    private async Task Tick(CancellationToken ct)
    {
        await _watches.Fresh(5, ct);
        if (_firing is null)
        {
            _firing = (await Open(ct)).ToDictionary(r => Str(r, "rule"), r => { if (Str(r, "q").Length > 0) _quiet.Add(Str(r, "rule")); return Str(r, "p"); });
            _seen = default;
        }

        foreach (var rule in _firing.Keys.Where(r => !Watched(r, _watches.All, _watches.Slos)).ToList()) await Gone(rule, ct);
        Checks(ct);
        await Write(ct);
        var now = DateTime.UtcNow;
        if (now - _beatAt >= TimeSpan.FromSeconds(Math.Min(5, _s.AlertSeconds))) { _beatAt = now; await Jobs(ct); }
        if (_goals.Count == 0 && now - _sloAt >= TimeSpan.FromSeconds(Math.Min(30, _s.AlertSeconds))) { _sloAt = now; foreach (var x in _watches.Slos.Where(x => x.Enabled)) _goals.Enqueue(x.Id); }
        // Hepsi birden uzun sürebilir (ilk doldurma, yavaş veritabanı): kira o arada bitmesin, yoklamalar beklemesin diye turlara bölünür
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.ElapsedMilliseconds < 2000 && _held > DateTime.UtcNow && _goals.TryDequeue(out var id);)
            if (_watches.Slos.FirstOrDefault(x => x.Id == id && x.Enabled) is { } x) await Goal(x, ct);
    }

    // ---- yoklamalar

    private void Checks(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var all = _watches.All.Where(w => w is { Enabled: true, Target: not null }).ToList();
        foreach (var id in _next.Keys.Except(all.Select(w => w.Id)).ToList()) _next.Remove(id);
        foreach (var w in all)
        {
            // Yeniden başlatmada hepsi aynı anda çıkmasın diye ilk yoklama dağıtılır; yeni ya da değişmiş olan hemen yoklanır
            if (!_next.TryGetValue(w.Id, out var n)) n = _next[w.Id] = (w.Since > now.AddMinutes(-1) ? now : now.AddSeconds(Random.Shared.NextDouble() * Math.Min(w.Target!.Every, 30)), w.Target!);
            else if (n.T != w.Target) n = _next[w.Id] = (now, w.Target!);
            if (n.At > now || !_busy.TryAdd(w.Id, true)) continue;
            // Gecikme birikmesin diye sıradaki zaman planlanandan sayılır, çok geride kaldıysa şimdiden
            _next[w.Id] = (n.At.AddSeconds(w.Target!.Every) is var t && t > now ? t : now.AddSeconds(w.Target.Every), w.Target);
            _ = Task.Run(() => Check(w, ct), CancellationToken.None);
        }
    }

    private async Task Check(Watch w, CancellationToken ct)
    {
        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                var (at, secrets) = (DateTime.UtcNow, Vault.Open(_protector, w.Target!));
                var o = await Checker.Run(w.Kind, w.Target!, ct, secrets);
                if (!o.Up)
                {
                    // Tek seferlik aksama uyarı sayılmaz: kısa bir aradan sonra bir kez daha denenir, kayda ikincisi geçer
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                    o = await Checker.Run(w.Kind, w.Target!, ct, secrets);
                }

                _done.Enqueue((w, at, o));
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            // Sonuç yazılmasaydı yoklama son iyi halinde kalmış görünürdü
            _log.LogError(e, "Check {Name} failed unexpectedly", w.Name);
            _done.Enqueue((w, DateTime.UtcNow, new(0, 0, "connection: " + e.Message.Split('\n')[0].Trim(), null)));
        }
        finally { _busy.TryRemove(w.Id, out _); }
    }

    private async Task Write(CancellationToken ct)
    {
        if (_done.IsEmpty) return;
        var l = new List<(Watch W, DateTime Ts, Outcome O)>();
        while (l.Count < 500 && _done.TryDequeue(out var x)) l.Add(x);
        try { await _store.Add(l, ct); }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException) { if (_done.Count < 5000) foreach (var x in l) _done.Enqueue(x); throw; }
        foreach (var (w, ts, o) in l)
        {
            // Yoklama sürerken silinen, kapatılan ya da değişen için haber verilmez
            if (_watches.All.FirstOrDefault(x => x.Id == w.Id) is not { Enabled: true } live || live.Target != w.Target) continue;
            var t = live.Target!;
            await Turn(live, live.RuleId, !o.Up, new(live.Name, "uptime", live.Service, live.Env, Count: o.Ms, Threshold: o.Code, Problem: o.Error, Detail: Shown(t.Url), Project: live.Project, From: ts, To: ts));
            if (!o.Up && live.WriteLog) await Line(live, $"{live.Name} is down: {o.Error}{(o.Code > 0 ? $" (HTTP {o.Code})" : "")}", o.Ms, ct);
            if (o.Expires is { } end && t.CertDays > 0) await Turn(live, live.CertRule, end < DateTime.UtcNow.AddDays(t.CertDays), new(live.Name, "cert", live.Service, live.Env, Count: Math.Floor((end - DateTime.UtcNow).TotalDays), Threshold: t.CertDays, Detail: Shown(t.Url), Project: live.Project, To: end));
        }
    }

    /// <summary>Sorgu bölümünde anahtar olabilir; bildirimlere ve listeye adresin yalnızca yolu yazılır.</summary>
    public static string Shown(string url) => url.IndexOfAny(['?', '#']) is >= 0 and var i ? url[..i] + "?…" : url;

    // ---- işler

    private async Task Jobs(CancellationToken ct)
    {
        var jobs = _watches.All.Where(w => w is { Enabled: true, Schedule: not null }).ToList();
        if (jobs.Count == 0) { _beats = null; return; }
        var now = DateTime.UtcNow;
        if (_beats is null) (_beats, _seen) = ([], now);
        // Başka sunucuya gelen haber biraz geç görünebilir; pencere geriye taşar
        await _store.Follow(_beats, [.. jobs.Select(w => w.Id)], _seen.AddMinutes(-2), ct);
        _seen = now;

        foreach (var w in jobs)
        {
            var beat = _beats.GetValueOrDefault(w.Id);
            var x = Beats.Evaluate(w, beat, now);
            if (Beats.Undecided(x.State, _firing!.GetValueOrDefault(w.RuleId))) continue;
            var opened = x.Bad && !_firing!.ContainsKey(w.RuleId);
            await Turn(w, w.RuleId, x.Bad, new(w.Name, "heartbeat", w.Service, w.Env, Count: beat.Code, Minutes: w.Schedule!.MaxRun, Problem: x.State, Detail: x.State == "failed" ? beat.Text : "", Project: w.Project, From: x.At ?? beat.Ended, To: beat.Arrived));
            if (opened && w.WriteLog) await Line(w, x.State switch { "failed" => $"Job {w.Name} failed{(beat.Code > 0 ? $" with exit code {beat.Code}" : "")}{(beat.Text.Length > 0 ? ": " + beat.Text : "")}", "long" => $"Job {w.Name} runs longer than {w.Schedule.MaxRun} minutes", _ => $"Job {w.Name} did not run at the expected time" }, double.NaN, ct);
        }
    }

    // ---- hedefler

    private async Task Goal(Slo x, CancellationToken ct)
    {
        try
        {
            await _slo.Collect(x, ct);
            if (!x.Alert || await _slo.Burn(x, ct) is not { } b) return;
            await Turn(x.RuleId, b.Fast || b.Slow, x.Channels, new(x.Name, "slo", x.Service, x.Env, Count: Math.Round(b.Fast ? b.Hour : b.SixHours, 1), Threshold: x.Percent, Minutes: b.Fast ? 60 : 360, Problem: b.Fast ? "fast" : "slow", Detail: b.Left.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture), Project: x.Project));
        }
        catch (ClickHouseException e) when (e.TimedOut || e.OutOfMemory) { _log.LogWarning("Target {Name} could not be measured: {Error}", x.Name, e.Message.Split('\n')[0]); }
    }

    // ---- artık izlenmeyenler

    /// <summary>Bu uyarıya hâlâ bakan var mı? Silinen, durdurulan ya da uyarısı kapatılan için yoktur.</summary>
    internal static bool Watched(string rule, IEnumerable<Watch> all, IEnumerable<Slo> slos) => rule.Split(':', 2) switch
    {
        ["mon", var id] => all.Any(w => w.Id == id && w.Enabled),
        ["cert", var id] => all.Any(w => w.Id == id && w is { Enabled: true, Target.CertDays: > 0 } && (w.Target.Url.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || w.Target.Url.StartsWith("wss:", StringComparison.OrdinalIgnoreCase))),
        ["slo", var id] => slos.Any(x => x.Id == id && x is { Enabled: true, Alert: true }),
        _ => true,
    };

    /// <summary>Uyarı açık kalmasın diye kapatılır; düzeldiği bilinmediği için "yeniden çalışıyor" denmez. Tanım silinmiş olabilir, içerik açılıştan alınır.</summary>
    private async Task Gone(string rule, CancellationToken ct)
    {
        var rows = await _ch.Query($"SELECT argMax(data, ts) AS d FROM {_ch.Db}.notices WHERE rule = {{r:String}} AND status = 'firing'", new Dictionary<string, object> { ["r"] = rule }, ct);
        if (rows.Count == 0 || Str(rows[0], "d") is not { Length: > 0 } text) { _firing!.Remove(rule); return; }
        var d = Notices.Read(text);
        var id = rule[(rule.IndexOf(':') + 1)..];
        var (w, slo) = (_watches.All.FirstOrDefault(x => x.Id == id), _watches.Slos.FirstOrDefault(x => x.Id == id));
        // Açılışın gittiği kanallar kayıtta adlarıyla durur
        var told = _meta.Channels.Where(c => d.Channels?.Contains(c.Name) == true).Select(c => c.Id);
        await Turn(rule, false, [.. (w?.Channels ?? slo?.Channels ?? []).Union(told)], d with { Rule = w?.Name ?? slo?.Name ?? d.Rule, Agg = "gone", From = null, To = null, Silenced = "", AckWithin = 0, Ai = "" });
    }

    // ---- haber

    private Task Turn(Watch w, string rule, bool bad, NoticeData d) => Turn(rule, bad, w.Channels, d);

    private async Task Turn(string rule, bool bad, string[] channels, NoticeData d)
    {
        // Uzun süren bir turda kira bitmiş olabilir: haberi, işi devralan sunucu verir
        if (_held < DateTime.UtcNow) return;
        var open = _firing!.TryGetValue(rule, out var why);
        if (!bad && !open) return;
        // Bakım ve üstlenme kurallarla aynı yoldan geçsin diye tanım kural gibi gösterilir
        var r = new Rule(rule, d.Rule, "monitor", true, "", d.Service, d.Env, 0, 0, channels, d.Project);
        if (bad && open && !(_quiet.Contains(rule) && await _duty.Silent(r, d) is null)) return;
        if (bad) _firing[rule] = d.Problem; else { _firing.Remove(rule); d = d with { Problem = why! }; }
        var silent = await _duty.Tell(r, new(Guid.NewGuid().ToString("N"), DateTime.UtcNow, rule, "alert", bad ? "firing" : "resolved", d with { Channels = [.. _meta.Channels.Where(c => c.Enabled && channels.Contains(c.Id)).Select(c => c.Name)] }));
        if (bad && silent) _quiet.Add(rule); else _quiet.Remove(rule);
        _log.LogInformation("Monitor {Name}: {Status}", d.Rule, bad ? d.Problem : d.Agg == "gone" ? "no longer watched" : "ok");
    }

    private async Task Line(Watch w, string text, double ms, CancellationToken ct)
    {
        // Yalnızca sorgu yapan sunucunun kuyruğunu veritabanına taşıyan yoktur
        if (!_s.Ingests) return;
        var e = new LogEvent { Timestamp = DateTime.UtcNow, TimeKnown = true, Level = "error", LevelKnown = true, Service = w.Service.Length > 0 ? w.Service : "monitors", Env = w.Env, Message = text, DurationMs = double.NaN };
        e.Set("monitor", w.Name);
        e.Set("monitor_kind", w.Kind);
        if (double.IsFinite(ms)) e.Set("check_ms", ms.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
        try { await _pipeline.Accept([e], default, new("monitors", "Monitors", w.Project), ct); }
        catch (QueueFullException) { }
    }
}
