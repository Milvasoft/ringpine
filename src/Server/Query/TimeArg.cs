using System.Globalization;
using System.Text.RegularExpressions;

namespace LogServer.Query;

/// <summary>"15m", "2h", "3d" gibi göreli ya da ISO zaman okur.</summary>
public static partial class TimeArg
{
    [GeneratedRegex(@"^-?(\d{1,5})\s*(s|m|h|d|w)$", RegexOptions.IgnoreCase)] private static partial Regex Relative();

    public static DateTime? Parse(string? s, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(s) || s == "now") return s == "now" ? now : null;
        var m = Relative().Match(s.Trim());
        if (m.Success)
        {
            var n = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
            return now - (char.ToLowerInvariant(m.Groups[2].Value[0]) switch { 's' => TimeSpan.FromSeconds(n), 'm' => TimeSpan.FromMinutes(n), 'h' => TimeSpan.FromHours(n), 'd' => TimeSpan.FromDays(n), _ => TimeSpan.FromDays(7 * n) });
        }

        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : throw new ArgumentException($"cannot read the time '{s}'; use 15m, 2h, 3d or an ISO date in UTC");
    }

    public static (DateTime From, DateTime To) Range(string? from, string? to, string fallback = "1h")
    {
        var now = DateTime.UtcNow;
        var t = Parse(to, now) ?? now.AddSeconds(1);
        var f = Parse(from, now) ?? Parse(fallback, t)!.Value;
        return f < t ? (f, t) : throw new ArgumentException("'from' must be before 'to'");
    }
}
