using System.Globalization;
using System.Text;

namespace LogServer.Ingest;

/// <summary>
/// Syslog iletisi: RFC 5424 ve RFC 3164. Eski biçime uyan az olduğu için eksik öncelik, zaman ya da bilgisayar adı hata değildir;
/// okunamayan kısım mesajda kalır. Hiçbir girdi bu ayrıştırıcıda hata vermez.
/// </summary>
public static class Syslog
{
    private static readonly string[] Levels = ["fatal", "fatal", "fatal", "error", "warn", "info", "info", "debug"];
    private static readonly string[] Facilities = ["kern", "user", "mail", "daemon", "auth", "syslog", "lpr", "news", "uucp", "cron", "authpriv", "ftp", "ntp", "audit", "alert", "clock", "local0", "local1", "local2", "local3", "local4", "local5", "local6", "local7"];

    public static string Level(int severity) => Levels[Math.Clamp(severity, 0, 7)];

    /// <param name="zone">Eski biçimin zamanı saat dilimi taşımaz; bu dilimde sayılır.</param>
    public static LogEvent Parse(ReadOnlySpan<byte> data, DateTime now, TimeZoneInfo zone)
    {
        var s = Encoding.UTF8.GetString(data.TrimEnd("\r\n\0 "u8));
        // rsyslog aldığı satır sonlarını #012 diye yazar; yığın izi tek satıra yapışmasın
        if (s.Contains("#012", StringComparison.Ordinal)) s = s.Replace("#012", "\n").Replace("#011", "\t").TrimEnd('\n');
        var e = new LogEvent { Timestamp = now };
        var i = 0;
        if (s.Length > 2 && s[0] == '<' && s.IndexOf('>', 1, Math.Min(4, s.Length - 1)) is > 1 and var end && int.TryParse(s.AsSpan(1, end - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var pri) && pri < 192)
        {
            e.Level = Levels[pri & 7];
            e.LevelKnown = true;
            e.Attributes.Add(new("facility", Facilities[pri >> 3]));
            i = end + 1;
        }

        if (!Modern(e, s, i)) Legacy(e, s, i, now, zone);
        Fields.SplitTrace(e);
        return Foreign.Finish(e);
    }

    private static bool Modern(LogEvent e, string s, int i)
    {
        if (i == 0 || i + 1 >= s.Length || s[i] != '1' || s[i + 1] != ' ') return false;
        i += 2;
        string? Word() { if (i >= s.Length) return null; var sp = s.IndexOf(' ', i); if (sp < 0) sp = s.Length; var w = s[i..sp]; i = sp + 1; return w; }
        if (Word() is not { } time || Word() is not { } host || Word() is not { } app || Word() is not { } pid || Word() is not { } id) return false;
        if (time != "-") { if (!DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) return false; e.Timestamp = t.UtcDateTime; e.TimeKnown = true; }
        if (host != "-") e.Host = host;
        if (app != "-") e.Service = app;
        if (pid != "-") e.Set("pid", pid);
        if (id != "-") e.Set("msgid", id);
        if (i < s.Length && s[i] == '[') i = Structured(e, s, i);
        else if (i < s.Length && s[i] == '-') i++;
        e.Message = i < s.Length ? s[i..].TrimStart(' ', '\uFEFF') : "";
        return true;
    }

    /// <summary>[id ad="değer" …] öbekleri. Bozuk öbekte durur; kalanı mesaja düşer.</summary>
    private static int Structured(LogEvent e, string s, int i)
    {
        while (i < s.Length && s[i] == '[')
        {
            var start = i++;
            var from = i;
            while (i < s.Length && s[i] is not (' ' or ']')) i++;
            var id = s[from..i];
            if (id.IndexOf('@') is > 0 and var at) id = id[..at];
            while (i < s.Length && s[i] == ' ')
            {
                while (i < s.Length && s[i] == ' ') i++;
                if (i < s.Length && s[i] == ']') break;
                var eq = s.IndexOf('=', i);
                if (eq < 0 || eq + 1 >= s.Length || s[eq + 1] != '"') return start;
                var key = s[i..eq];
                var v = new StringBuilder();
                for (i = eq + 2; i < s.Length && s[i] != '"'; i++) { if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] is '"' or '\\' or ']') i++; v.Append(s[i]); }
                if (i++ >= s.Length) return start;
                // timeQuality yalnızca gönderenin saat ayarını anlatır
                if (id != "timeQuality") e.Set(key is "trace_id" or "traceId" or "span_id" or "spanId" or "env" or "version" ? key switch { "traceId" => "trace_id", "spanId" => "span_id", _ => key } : id + "." + key, v.ToString());
            }

            if (i >= s.Length || s[i] != ']') return start;
            i++;
        }

        return i;
    }

    private static void Legacy(LogEvent e, string s, int i, DateTime now, TimeZoneInfo zone)
    {
        // Cisco satırları "sıra: *zaman" diye başlar
        var p = i;
        while (p < s.Length && char.IsAsciiDigit(s[p])) p++;
        if (p > i && p + 1 < s.Length && s[p] == ':' && s[p + 1] == ' ') i = p + 2;
        if (i < s.Length && s[i] is '*' or '.') i++;

        if (Time(s, i, now, zone, out var time, out var next)) { e.Timestamp = time; e.TimeKnown = true; i = next; }
        else { e.Message = s[i..].TrimStart(); return; }

        while (i < s.Length && s[i] == ' ') i++;
        var sp = s.IndexOf(' ', i);
        var first = sp < 0 ? s.AsSpan(i) : s.AsSpan(i, sp - i);
        // Yerel iletilerde bilgisayar adı olmaz; ilk sözcük doğrudan "etiket:" ya da "etiket[no]:" olur
        if (sp > 0 && !IsTag(first)) { if (IsHost(first)) { e.Host = first.ToString(); i = sp + 1; while (i < s.Length && s[i] == ' ') i++; sp = s.IndexOf(' ', i); first = sp < 0 ? s.AsSpan(i) : s.AsSpan(i, sp - i); } }
        if (IsTag(first))
        {
            var tag = first.TrimEnd(':');
            if (tag.IndexOf('[') is > 0 and var b) { if (tag[b..].Trim("[]") is { Length: > 0 } pid) e.Set("pid", pid.ToString()); tag = tag[..b]; }
            e.Service = tag.ToString();
            i = sp < 0 ? s.Length : sp + 1;
        }

        e.Message = s[i..].TrimStart(' ', '\uFEFF');
    }

    private static bool IsHost(ReadOnlySpan<char> w) => w.Length is > 0 and < 256 && w.IndexOfAnyExcept(HostChars) < 0;
    private static readonly System.Buffers.SearchValues<char> HostChars = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-_:"), TagChars = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-_/@()");

    private static bool IsTag(ReadOnlySpan<char> w)
    {
        if (w.Length < 2 || w[^1] is not (':' or ']')) return false;
        w = w.TrimEnd(':');
        if (w.IndexOf('[') is >= 0 and var b) { if (w[^1] != ']') return false; w = w[..b]; }
        return w.Length is > 0 and <= 128 && w.IndexOfAnyExcept(TagChars) < 0;
    }

    /// <summary>"Oct 11 22:14:15[.123]", yılı yazılmış hali ve ISO 8601.</summary>
    private static bool Time(string s, int i, DateTime now, TimeZoneInfo zone, out DateTime time, out int next)
    {
        time = default; next = i;
        if (i + 15 > s.Length) return false;
        if (char.IsAsciiDigit(s[i]))
        {
            var sp = s.IndexOf(' ', i);
            if (sp < 0) sp = s.Length;
            if (sp - i < 19 || s[i + 4] != '-' || s[i + 10] != 'T' || !DateTimeOffset.TryParse(s.AsSpan(i, sp - i), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var iso)) return false;
            time = iso.UtcDateTime; next = sp;
            return true;
        }

        var month = "JanFebMarAprMayJunJulAugSepOctNovDec".IndexOf(s.Substring(i, 3), StringComparison.Ordinal);
        if (month < 0 || month % 3 != 0 || s[i + 3] != ' ') return false;
        month = month / 3 + 1;
        var p = i + 4;
        int Number(int max) { while (p < s.Length && s[p] == ' ') p++; var a = p; while (p < s.Length && p - a < max && char.IsAsciiDigit(s[p])) p++; return p > a ? int.Parse(s.AsSpan(a, p - a), CultureInfo.InvariantCulture) : -1; }
        var day = Number(2);
        var year = 0;
        if (p + 5 < s.Length && s[p] == ' ' && char.IsAsciiDigit(s[p + 1]) && s[p + 3] != ':') { year = Number(4); if (year < 1970) return false; }
        var h = Number(2); if (p >= s.Length || s[p++] != ':') return false;
        var m = Number(2); if (p >= s.Length || s[p++] != ':') return false;
        var sec = Number(2);
        if (day is < 1 or > 31 || h is < 0 or > 23 || m is < 0 or > 59 || sec is < 0 or > 60) return false;
        long ticks = 0;
        if (p + 1 < s.Length && s[p] == '.' && char.IsAsciiDigit(s[p + 1])) { p++; long unit = TimeSpan.TicksPerSecond; while (p < s.Length && char.IsAsciiDigit(s[p])) { unit /= 10; ticks += (s[p++] - '0') * unit; } }
        if (p < s.Length && s[p] == ':') p++;
        if (p < s.Length && s[p] != ' ') return false;

        // Yıl yazılmaz: şimdiye en yakın yıl seçilir, yılbaşında gelen aralık satırı geleceğe düşmez
        var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        if (year == 0) year = month - local.Month > 6 ? local.Year - 1 : local.Month - month > 6 ? local.Year + 1 : local.Year;
        if (day > DateTime.DaysInMonth(year, month)) return false;
        var t = new DateTime(year, month, day, h, m, Math.Min(sec, 59)).AddTicks(ticks);
        if (zone.IsInvalidTime(t)) t = t.AddHours(1); // yaz saatine geçişte atlanan saat
        time = TimeZoneInfo.ConvertTimeToUtc(t, zone); next = p;
        return true;
    }
}
