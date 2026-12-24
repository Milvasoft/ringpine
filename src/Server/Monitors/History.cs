using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Monitors;

/// <param name="Sum">Başarılı yoklamaların toplam süresi, ms.</param>
public readonly record struct Slice(long Checks, long Failed, double Sum, double Max);

/// <param name="Slices">Eskiden yeniye, eşit uzunlukta. Yoklama yapılmamış dilimde Checks 0'dır.</param>
public sealed record Past(Slice[] Slices)
{
    public long Checks => Slices.Sum(x => x.Checks);
    public long Failed => Slices.Sum(x => x.Failed);
    public double? Avg => Checks - Failed is > 0 and var ok ? Slices.Sum(x => x.Sum) / ok : null;
    public double? Max => Checks > Failed ? Slices.Max(x => x.Max) : null;
}

/// <summary>
/// Bütün yoklamaların dilim dilim geçmişi, tek sorguyla. Geçmiş dilimler bellekte kalır ve yalnızca son ikisi yeniden okunur; veritabanı kapalıyken
/// bekleyen sonuçlar geriye yazılabildiği için arada bir hepsi baştan okunur. Bellekteki veri kişiye bağlı değildir: kime ne gösterileceğine çağıran karar verir.
/// </summary>
public sealed class History(ClickHouse ch)
{
    /// <param name="Step">Bir dilim, saniye.</param>
    public sealed record Window(string Name, int Step, int Count)
    {
        /// <summary>İlk dilimin başı; son dilim şu an sürendir.</summary>
        public DateTime From(DateTime now) => DateTime.UnixEpoch.AddSeconds((Slot(now) - Count + 1) * Step);
        internal long Slot(DateTime t) => (long)Math.Floor((t - DateTime.UnixEpoch).TotalSeconds / Step);
    }

    public static readonly Window[] Windows = [new("24h", 1800, 48), new("7d", 10800, 56), new("30d", 43200, 60), new("90d", 86400, 90)];
    public static Window Of(string? name) => Windows.FirstOrDefault(x => x.Name == name) ?? Windows[0];

    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(10);
    private readonly ClickHouse _ch = ch;
    private sealed class Store { public readonly SemaphoreSlim Gate = new(1, 1); public Dictionary<string, Dictionary<long, Slice>> Lines = []; public DateTime Whole, Read; public long Last; }
    private readonly Dictionary<string, Store> _stores = Windows.ToDictionary(x => x.Name, _ => new Store());

    /// <param name="all">Bellekte tutulacak yoklamaların hepsi.</param>
    /// <param name="wanted">Döndürülecek olanlar.</param>
    public async Task<Dictionary<string, Past>> Get(Window w, IReadOnlyCollection<string> all, IReadOnlyCollection<string> wanted, DateTime now, CancellationToken ct)
    {
        var s = _stores[w.Name];
        await s.Gate.WaitAsync(ct);
        try
        {
            var (last, first) = (w.Slot(now), w.Slot(now) - w.Count + 1);
            var whole = now - s.Whole > (w.Step < 3600 ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(1));
            var fresh = whole ? [.. all] : all.Where(i => !s.Lines.ContainsKey(i)).ToArray();
            var known = whole || now - s.Read < Rest ? [] : all.Where(s.Lines.ContainsKey).ToArray();
            var tail = Math.Max(first, s.Last - 1);
            // İkisi de okunmadan bellektekine dokunulmaz: yarıda kalan okuma boşluk bırakmasın
            var rows = (Fresh: await Read(w, fresh, first, ct), Tail: await Read(w, known, tail, ct));
            if (whole) (s.Lines, s.Whole) = ([], now);
            foreach (var i in fresh) s.Lines[i] = [];
            foreach (var i in known) foreach (var k in s.Lines[i].Keys.Where(k => k >= tail).ToList()) s.Lines[i].Remove(k);
            foreach (var (id, slot, x) in rows.Fresh.Concat(rows.Tail)) s.Lines[id][slot] = x;
            if (fresh.Length + known.Length > 0)
            {
                var ids = all.ToHashSet();
                foreach (var i in s.Lines.Keys.Where(i => !ids.Contains(i)).ToList()) s.Lines.Remove(i);
                foreach (var l in s.Lines.Values) foreach (var k in l.Keys.Where(k => k < first).ToList()) l.Remove(k);
            }

            if (whole || known.Length > 0) (s.Read, s.Last) = (now, last);
            return wanted.Where(s.Lines.ContainsKey).ToDictionary(i => i, i => new Past([.. Enumerable.Range(0, w.Count).Select(n => s.Lines[i].GetValueOrDefault(first + n))]));
        }
        finally { s.Gate.Release(); }
    }

    private async Task<List<(string Id, long Slot, Slice X)>> Read(Window w, string[] ids, long from, CancellationToken ct) =>
        ids.Length == 0 ? [] : [.. (await _ch.Query($"""
            SELECT monitor, intDiv(toUnixTimestamp(ts), {w.Step}) AS slot, count() AS n, countIf(status = 'down') AS bad, sumIf(ms, status = 'up') AS total, maxIf(ms, status = 'up') AS slowest
            FROM {_ch.Db}.checks WHERE monitor IN {"{ids:Array(String)}"} AND ts >= {"{from:DateTime64(3, 'UTC')}"} GROUP BY monitor, slot
            """, new Dictionary<string, object> { ["ids"] = ids, ["from"] = DateTime.UnixEpoch.AddSeconds(from * w.Step) }, ct))
            .Select(r => (Str(r, "monitor"), (long)Num(r, "slot"), new Slice((long)Num(r, "n"), (long)Num(r, "bad"), Num(r, "total"), Num(r, "slowest"))))];
}

/// <param name="Ended">Yeniden erişildiği an. Boşsa sürüyor ya da <paramref name="Lost"/>.</param>
/// <param name="Last">Son başarısız yoklama.</param>
/// <param name="Before">Dönem başlarken zaten sürüyordu; gerçek başlangıcı daha eskidir.</param>
/// <param name="Lost">Yoklama bu sırada durmuş; ne zaman düzeldiği bilinmiyor.</param>
public sealed record Outage(DateTime Started, DateTime? Ended, DateTime Last, long Checks, int Code, string Error, bool Before, bool Lost);

public static class Outages
{
    /// <summary>Art arda aynı sonucu veren yoklamalar. Code ve Error ilkinindir.</summary>
    public sealed record Stretch(bool Up, DateTime First, DateTime Last, long Checks, int Code, string Error);

    /// <param name="all">Yeniden eskiye. Sorgu sınırına takılmadıysa en eskisi dönemin ilkidir.</param>
    /// <param name="cut">Daha eskileri de var.</param>
    public static List<Outage> Of(IReadOnlyList<Stretch> all, DateTime from, DateTime now, int every, bool cut, bool enabled)
    {
        var quiet = TimeSpan.FromSeconds(Math.Max(600, every * 3));
        var l = new List<Outage>();
        for (var i = 0; i < all.Count; i++)
        {
            var x = all[i];
            if (x.Up) continue;
            DateTime? next = i > 0 ? all[i - 1].First : null;
            var lost = (next ?? now) - x.Last > quiet || next is null && !enabled;
            l.Add(new(x.First, lost ? null : next, x.Last, x.Checks, x.Code, x.Error, !cut && i == all.Count - 1 && x.First - from < quiet, lost));
        }

        return l;
    }
}
