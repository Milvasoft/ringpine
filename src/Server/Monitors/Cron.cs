using System.Numerics;

namespace LogServer.Monitors;

/// <summary>
/// Beş alanlı cron zamanı: dakika saat gün ay haftanın günü. *, liste, aralık, adım ve İngilizce kısaltmalar geçer.
/// Günle haftanın günü birlikte yazılmışsa cron'daki gibi biri yeter.
/// </summary>
public sealed class Cron
{
    private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"], Days = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];
    private readonly ulong _minutes, _hours, _days, _months, _weekdays;
    private readonly bool _anyDay, _anyWeekday;

    private Cron(string[] f)
    {
        _minutes = Set(f[0], 0, 59, []);
        _hours = Set(f[1], 0, 23, []);
        _days = Set(f[2], 1, 31, []);
        _months = Set(f[3], 1, 12, Months);
        var w = Set(f[4], 0, 7, Days);
        _weekdays = (w | w >> 7) & 0x7f; // 7 de pazardır
        // "*/2" gibi yıldızla başlayan alan da kısıtlanmamış sayılır; cron böyle davranır
        (_anyDay, _anyWeekday) = (f[2][0] == '*', f[4][0] == '*');
    }

    /// <exception cref="ArgumentException">cron_invalid</exception>
    public static Cron Parse(string? text)
    {
        text = text?.Trim().ToLowerInvariant() ?? "";
        text = text switch { "@hourly" => "0 * * * *", "@daily" or "@midnight" => "0 0 * * *", "@weekly" => "0 0 * * 0", "@monthly" => "0 0 1 * *", "@yearly" or "@annually" => "0 0 1 1 *", _ => text };
        var f = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return f.Length == 5 && text.Length <= 200 ? new(f) : throw new ArgumentException("cron_invalid");
    }

    private static ulong Set(string field, int min, int max, string[] names)
    {
        int Value(string v)
        {
            var i = Array.IndexOf(names, v);
            return i >= 0 ? i + min : v.Length is 1 or 2 && v.All(char.IsAsciiDigit) && int.Parse(v) is var n && n >= min && n <= max ? n : throw new ArgumentException("cron_invalid");
        }

        ulong set = 0;
        foreach (var part in field.Split(','))
        {
            var step = part.Split('/');
            if (step.Length > 2 || step[0].Length == 0) throw new ArgumentException("cron_invalid");
            var every = step.Length == 1 ? 1 : step[1].Length is 1 or 2 && step[1].All(char.IsAsciiDigit) && int.Parse(step[1]) is > 0 and var e ? e : throw new ArgumentException("cron_invalid");
            int from = min, to = max;
            if (step[0] != "*")
            {
                var range = step[0].Split('-');
                if (range.Length > 2) throw new ArgumentException("cron_invalid");
                from = Value(range[0]);
                to = range.Length == 2 ? Value(range[1]) : step.Length == 2 ? max : from; // "5/15": 5'ten başlayıp sona kadar
                if (to < from) throw new ArgumentException("cron_invalid");
            }

            for (var i = from; i <= to; i += every) set |= 1UL << i;
        }

        return set;
    }

    private bool Day(DateTime d)
    {
        if ((_months >> d.Month & 1) == 0) return false;
        bool day = (_days >> d.Day & 1) != 0, week = (_weekdays >> (int)d.DayOfWeek & 1) != 0;
        return _anyDay || _anyWeekday ? day && week : day || week;
    }

    /// <summary>
    /// Verilen andan sonraki ilk zaman (UTC); dört yıl içinde yoksa null (30 Şubat gibi).
    /// Saat ileri alınırken atlanan zaman geçişten hemen sonraya kayar, geri alınırken iki kez yaşanan zaman bir kez sayılır.
    /// </summary>
    public DateTime? Next(DateTime utc, TimeZoneInfo zone)
    {
        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        // Saat geçişi en çok birkaç saat kaydırır; biraz geriden başlanır, geçmişte kaldığı kesin olanlar çevrilmeden atlanır
        var start = TimeZoneInfo.ConvertTimeFromUtc(utc, zone).AddHours(-3);
        for (var day = start.Date; day <= start.AddDays(1465); day = day.AddDays(1))
        {
            if (!Day(day)) continue;
            for (var h = _hours; h != 0; h &= h - 1)
                for (var m = _minutes; m != 0; m &= m - 1)
                {
                    var local = day.AddMinutes(BitOperations.TrailingZeroCount(h) * 60 + BitOperations.TrailingZeroCount(m));
                    if (local >= start && Utc(local, zone) is var at && at > utc) return at;
                }
        }

        return null;
    }

    private static DateTime Utc(DateTime local, TimeZoneInfo zone)
    {
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        // Belirsiz zamanda ilki alınır: ileri olan (yaz saati) kayma daha erken bir UTC verir
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }

    /// <summary>Art arda iki çalışma arasındaki en uzun süre; önündeki bir yıla ve en çok 1500 çalışmaya bakılır.</summary>
    public TimeSpan Longest(DateTime from, TimeZoneInfo zone)
    {
        var (max, at) = (TimeSpan.Zero, Next(from, zone));
        for (var i = 0; i < 1500 && at is { } a && a < from.AddDays(800); i++)
        {
            if (Next(a, zone) is not { } b) return TimeSpan.MaxValue;
            if (b - a > max) max = b - a;
            at = b;
        }

        return at is null ? TimeSpan.MaxValue : max;
    }

    /// <exception cref="ArgumentException">zone_invalid</exception>
    public static TimeZoneInfo Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "UTC" or "Etc/UTC") return TimeZoneInfo.Utc;
        return id.Length <= 60 && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : throw new ArgumentException("zone_invalid");
    }
}
