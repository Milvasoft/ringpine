using System.Text.Json;
using LogServer.Ingest;
using LogServer.Monitors;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Status;

/// <summary>Sayfa listesini tazeler; kesintide olay açıp kapatır ve gelişmeleri abonelere yollar. Son iki işi birden çok sunucudan yalnızca kirayı alan yapar.</summary>
public sealed class StatusWorker(StatusStore store, StatusMail mail, Watches watches, MetaStore meta, ClickHouse ch, Bootstrap boot, ILogger<StatusWorker> log) : BackgroundService
{
    private readonly StatusStore _store = store;
    private readonly StatusMail _mail = mail;
    private readonly Watches _watches = watches;
    private readonly MetaStore _meta = meta;
    private readonly ClickHouse _ch = ch;
    private readonly Bootstrap _boot = boot;
    private readonly ILogger<StatusWorker> _log = log;
    private static readonly TimeSpan Hold = TimeSpan.FromMinutes(2), Late = TimeSpan.FromDays(1);
    private const string Who = "status";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (!_meta.Ready) await Task.Delay(500, stop);
            for (var first = true; !stop.IsCancellationRequested; first = false)
            {
                try
                {
                    await _store.Load(stop);
                    if (!first && _boot.Works && !_meta.Paused && _store.Enabled) await Work(stop);
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ClickHouseException or HttpRequestException or TaskCanceledException or JsonException) { _log.LogWarning("Status pages could not be refreshed, will retry: {Error}", e.Message.Split('\n')[0]); }
                catch (Exception e) when (!stop.IsCancellationRequested) { _log.LogError(e, "Status pages could not be refreshed"); }
                await Task.Delay(TimeSpan.FromSeconds(15), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    internal async Task Work(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var pages = _store.Pages.Where(p => p.Published).ToList();
        var auto = pages.Where(p => p.AutoIncidents || _store.Incidents(p.Id).Any(i => i.Auto.Length > 0 && i.To is null)).ToList();
        var news = pages.SelectMany(p => _store.Incidents(p.Id).SelectMany(i => i.Updates.Where(u => u.Notify && u.At > now - Late).Select(u => (p, i, u)))).Where(x => _mail.Ready(x.p)).OrderBy(x => x.u.At).ToList();
        // Yapılacak iş yokken kira da istenmez
        if (auto.Count == 0 && news.Count == 0) return;
        if (!await _meta.Lease("status", Hold, ct)) return;
        if (auto.Count > 0) await Auto(auto, now, ct);
        if (news.Count == 0) return;
        var sent = (await _meta.List(StatusStore.MailKind, ct)).ToDictionary(x => x.Key, x => x.Value.GetProperty("at").GetDateTime().ToUniversalTime());
        foreach (var (p, i, u) in news.Where(x => !sent.ContainsKey(x.u.Id)))
        {
            // Önceki gönderim uzun sürdüyse kirayı başka sunucu almış, sıradakini de o yollamış olabilir
            if (!await _meta.Lease("status", Hold, ct)) return;
            if (await _meta.Get(StatusStore.MailKind, u.Id, ct) is not null) continue;
            // Önce işaretlenir: yarıda kalan gönderim tekrarlanmaz, kimse aynı iletiyi iki kez almaz
            await _meta.Put(StatusStore.MailKind, u.Id, JsonSerializer.Serialize(new { at = DateTime.UtcNow }), ct);
            await _mail.Announce(p, i, u, () => _meta.Lease("status", Hold, ct), ct);
        }
        foreach (var (id, _) in sent.Where(x => x.Value < now - (x.Key.StartsWith(StatusStore.AutoMark, StringComparison.Ordinal) ? TimeSpan.FromDays(90) : Late + Late))) await _meta.Put(StatusStore.MailKind, id, "{}", ct, deleted: true);
    }

    private async Task Auto(List<StatusPage> pages, DateTime now, CancellationToken ct)
    {
        await _watches.Fresh(5, ct);
        var live = _watches.All.Where(w => w.Enabled).ToDictionary(w => w.Id);
        var rules = pages.SelectMany(p => p.Parts).Where(x => live.ContainsKey(x.Monitor)).Select(x => "mon:" + x.Monitor).Distinct().ToArray();
        // Uygulamadaki bakım zamanında susturulmuş uyarı dışarıya da duyurulmaz
        var last = rules.Length == 0 ? [] : await _ch.Query($"SELECT rule, argMax(status, ts) AS s, argMax(JSONExtractString(data, 'silenced'), ts) AS q, argMax(JSONExtractString(data, 'agg'), ts) AS g, max(ts) AS last FROM {_ch.Db}.notices WHERE rule IN {{r:Array(String)}} GROUP BY rule", new Dictionary<string, object> { ["r"] = rules }, ct);
        var firing = last.Where(r => Str(r, "s") == "firing" && Str(r, "q").Length == 0).ToDictionary(r => Str(r, "rule")[4..], r => Time(r, "last"));
        // Uyarısı "artık izlenmiyor" diye kapananın düzeldiği bilinmez; hemen yeniden açılmış olsa da
        var known = live.Keys.Except(last.Where(r => Str(r, "g") == "gone").Select(r => Str(r, "rule")[4..])).ToHashSet();
        foreach (var p in pages)
            foreach (var i in Plan(p, [.. _store.Incidents(p.Id)], firing, known, now, StatusText.Of(_store.Language(p)), live.ToDictionary(x => x.Key, x => x.Value.Since)))
            {
                if (i.To is null && (await _meta.Get(StatusStore.MailKind, StatusStore.Gone(i), ct) is not null || !await StatusEndpoints.Room(_store, p, now, ct))) continue;
                await _store.Writing.WaitAsync(ct);
                try
                {
                    // Kapatılacak olaya bu arada biri yazmış olabilir
                    if (i.To is not null) { if (await _store.Read(i.Id, ct) is not { To: null } fresh) continue; await _store.Save(fresh with { To = i.To, Updates = [.. fresh.Updates, i.Updates[^1]] }, ct); }
                    else await _store.Save(i, ct);
                }
                finally { _store.Writing.Release(); }
                _log.LogInformation("Status page {Page}: incident {State} for {Part}", p.Slug, i.To is null ? "opened" : "closed", i.Auto.Split('|')[0]);
            }
    }

    /// <summary>Açılacak ve kapanacak olaylar.</summary>
    /// <param name="firing">Uyarısı açık yoklamalar ve uyarının zamanı.</param>
    /// <param name="live">Çalışan ve son durumu bilinen yoklamalar; durdurulan için "yeniden yanıt veriyor" denmez.</param>
    /// <param name="resumed">Yoklamanın son açıldığı ya da değiştiği an.</param>
    internal static List<Incident> Plan(StatusPage p, List<Incident> all, IReadOnlyDictionary<string, DateTime> firing, IReadOnlySet<string> live, DateTime now, StatusText w, IReadOnlyDictionary<string, DateTime>? resumed = null)
    {
        static string NewId() => Guid.NewGuid().ToString("N")[..12];
        var plan = new List<Incident>();
        foreach (var i in all.Where(i => i.Auto.Length > 0 && i.To is null))
        {
            var key = i.Auto.Split('|')[0];
            var part = p.Parts.FirstOrDefault(x => x.Key == key);
            if (part is not null && firing.ContainsKey(part.Monitor)) continue;
            plan.Add(i with { To = now, Updates = [new(NewId(), now, "resolved", part is null || !live.Contains(part.Monitor) ? "" : w.F("autoDone", "name", part.Name), true, Who)] });
        }
        if (!p.AutoIncidents) return plan;
        foreach (var x in p.Parts)
        {
            if (x.Monitor.Length == 0 || !firing.TryGetValue(x.Monitor, out var since) || since > now.AddMinutes(-p.AutoAfter)) continue;
            // Bakımda başlayan sorun için süre bakım bitince sayılır: düzeldiğini görecek ilk yoklama daha yapılmamış olabilir
            var start = all.Where(i => i.Maintenance && i.To > since && i.To <= now && i.From <= now && i.Affected.Any(a => a.Key == x.Key)).Select(i => i.To!.Value).Append(since).Max();
            if (start > now.AddMinutes(-p.AutoAfter)) continue;
            // Bir kişinin çözüldü dediği kesinti sürüyor olsa da aynı uyarı ikinci bir olay açmaz
            var mark = $"{x.Key}|{since:O}";
            // Yoklama durdurulduğu için kapanan olay bunun dışındadır: yeniden açılan yoklama hâlâ başarısızsa kesinti yeniden duyurulur
            static bool Paused(Incident i) => i.To is not null && i.Updates.LastOrDefault() is { By: Who, State: "resolved", Text: "" };
            if (all.Any(i => i.Auto == mark && Paused(i)))
            {
                if (resumed?.GetValueOrDefault(x.Monitor) is not { } again || again > now.AddMinutes(-Math.Max(1, p.AutoAfter))) continue;
                if (again > start) start = again;
            }
            if (all.Any(i => i.Auto == mark && !Paused(i) || i.Affected.Any(a => a.Key == x.Key) && i.Open(now))) continue;
            if (all.Count(i => i.Auto.Length > 0 && i.To is null) + plan.Count(i => i.To is null) >= 20) break;
            plan.Add(new(NewId(), p.Id, "incident", w.F("autoTitle", "name", x.Name), [new(x.Key, "down")], start, null, [new(NewId(), now, "investigating", w.F("autoText", "name", x.Name), true, Who)], mark));
        }
        return plan;
    }
}
