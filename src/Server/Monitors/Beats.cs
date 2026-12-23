namespace LogServer.Monitors;

/// <summary>Bir işin bildirdikleri: son başlama, son bitiş ve sonucu.</summary>
public readonly record struct Beat(DateTime? Started, DateTime? Ended, bool Ok, int Code, string Text)
{
    public bool Running => Started > (Ended ?? DateTime.MinValue);
    /// <summary>Son haber. Uzun süren işin bitişi de sayılır: o sırada atlanan zamanlar kaçırılmış değildir.</summary>
    public DateTime? Arrived => Running ? Started : Ended;

    public Beat With(string status, DateTime ts, int code, string text) => status == "start"
        ? ts > (Started ?? DateTime.MinValue) ? this with { Started = ts } : this
        : ts > (Ended ?? DateTime.MinValue) ? this with { Ended = ts, Ok = status == "ok", Code = code, Text = text } : this;
}

/// <param name="State">waiting: hiç haber gelmedi. ok, running, late (bekleme payı içinde), missing, failed, long, paused.</param>
/// <param name="Due">Sıradaki çalışmanın beklendiği zaman.</param>
/// <param name="At">Sorunun başladığı an.</param>
public sealed record BeatState(string State, DateTime? Due, DateTime? At = null)
{
    public bool Bad => State is "missing" or "failed" or "long";
}

public sealed record Run(DateTime? Start, DateTime? End, string Status, double? Ms, int Code, string Text);

public static class Beats
{
    // Saatler birebir aynı değildir: zamanından az önce gelen haber o çalışmanın haberidir
    private static readonly TimeSpan Early = TimeSpan.FromSeconds(30);

    public static BeatState Evaluate(Watch w, Beat b, DateTime now)
    {
        var s = w.Schedule!;
        if (!w.Enabled) return new("paused", null);
        if (b.Arrived is not { } last) return new("waiting", null);
        var from = last > w.Since ? last : w.Since;
        DateTime? due, end = b.Running && s.MaxRun > 0 ? b.Started!.Value.AddMinutes(s.MaxRun) : null;
        // Kaydedildikten sonra makinenin listesinden çıkan saat dilimi tek işi etkiler: zamanı bilinmez, sonucu yine izlenir
        try { due = s.Cron.Length == 0 ? from.AddMinutes(s.Every) : Cron.Parse(s.Cron).Next(from + Early, Cron.Zone(s.Zone)); }
        catch (ArgumentException) { due = null; }
        if (end < now && end > w.Since) return new("long", due, end);
        // Süresi içindeki iş sıradaki zamanı kaçırmış sayılmaz; süresini aşmış ve o arada durdurulup açılmış olan sayılır
        if (due is { } d && d.AddMinutes(s.Grace) < now && !(end >= now)) return new("missing", d, d);
        if (b.Running) return new("running", due);
        if (!b.Ok) return new("failed", due, b.Ended);
        return new(due < now ? "late" : "ok", due);
    }

    /// <summary>Başarısız olan iş yeniden başlayınca düzelmiş sayılmaz; uyarıyı ancak iyi biten çalışma kapatır.</summary>
    public static bool Undecided(string state, string? open) => state == "waiting" || state == "running" && open == "failed";

    /// <summary>Eskiden yeniye verilen haberleri çalışmalara eşler; sonuç yeniden eskiye sıralıdır.</summary>
    public static List<Run> Runs(IEnumerable<(DateTime Ts, string Status, int Code, string Text)> rows)
    {
        var l = new List<Run>();
        DateTime? open = null;
        foreach (var (ts, status, code, text) in rows)
        {
            if (status == "start")
            {
                if (open is { } lost) l.Add(new(lost, null, "unfinished", null, 0, ""));
                open = ts;
                continue;
            }

            l.Add(new(open, ts, status, open is { } o ? (ts - o).TotalMilliseconds : null, code, text));
            open = null;
        }

        if (open is { } on) l.Add(new(on, null, "running", null, 0, ""));
        l.Reverse();
        return l;
    }
}
