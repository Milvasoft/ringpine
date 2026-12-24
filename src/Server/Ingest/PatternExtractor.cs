using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;

namespace LogServer.Ingest;

/// <summary>
/// Her logu değişmez bir kalıba bağlar. Yöntem durumsuzdur: aynı metin her sunucuda ve her zaman aynı kimliği verir,
/// bu yüzden sunucu çoğaltılınca veya yeniden başlayınca eski kalıplar "yeni" görünmez.
/// Benzer kalıpların birleştirilmesi (Drain benzeri adım) ayrıca, sorgu tarafında takma adla yapılır.
/// </summary>
public static class PatternExtractor
{
    private const int MaxTemplate = 400;

    public static string Apply(LogEvent e)
    {
        StackParser.Fill(e);
        // Değer yeri olmayan şablon çoğu kez hazır doldurulmuş metindir (log.Error($"... {id}")); o da mesaj gibi sadeleştirilir
        var template = e.Template.Length == 0 ? Normalize(e.Message) : e.Template.Contains('{') ? e.Template : Normalize(e.Template);
        if (template.Length > MaxTemplate) template = template[..MaxTemplate];
        // Genel bir catch cümlesi altında farklı hatalar toplanmasın diye hata türü ve ilk uygulama satırı da kimliğe girer.
        // Seviye de girer: istek satırının 500'lü (error) hali 200'lü (info) halinin içinde kaybolmasın.
        var key = e.Level + "\n" + (e.ExceptionType.Length == 0 && e.SourceFunction.Length == 0 ? template : $"{template}\n{e.ExceptionType}\n{(e.ExceptionType.Length > 0 ? e.SourceFunction : "")}");
        e.PatternId = Hash(e.Group.Length > 0 ? $"{e.Level}\ngroup\n{e.Group}" : key);
        return template;
    }

    public static ulong Hash(string s)
    {
        var h = XxHash3.HashToUInt64(MemoryMarshal.AsBytes(s.AsSpan()));
        return h == 0 ? 1 : h;
    }

    /// <summary>Mesajdaki değişken parçaları &lt;*&gt; ile değiştirir. Yalnızca ilk satır kalıba girer.</summary>
    public static string Normalize(string message)
    {
        var s = message.AsSpan();
        var nl = s.IndexOfAny('\r', '\n');
        if (nl > 0) s = s[..nl];
        if (s.Length > 2000) s = s[..2000];
        var sb = new StringBuilder(Math.Min(s.Length, MaxTemplate) + 16);
        var i = 0;
        while (i < s.Length && sb.Length < MaxTemplate)
        {
            var c = s[i];
            if (c is '"' or '\'' or '`')
            {
                var end = s[(i + 1)..].IndexOf(c);
                // Kesme işareti (don't, Ankara'da) tırnak sayılmaz
                var opens = i == 0 || !char.IsLetterOrDigit(s[i - 1]);
                if (opens && end >= 0 && end < 300) { sb.Append(c); Star(sb); sb.Append(c); i += end + 2; continue; }
                sb.Append(c); i++; continue;
            }

            if (c == '<') // maskelenmiş değer: <email:1a2b3c4d>
            {
                var end = s[i..].IndexOf('>');
                if (end is > 0 and < 40 && s.Slice(i, end).Contains(':')) { Star(sb); i += end + 1; continue; }
            }

            if (!IsWord(c)) { sb.Append(c); i++; continue; }
            var j = i;
            bool digit = false, sep = false;
            while (j < s.Length && (IsWord(s[j]) || (IsInner(s[j]) && j + 1 < s.Length && IsWord(s[j + 1]))))
            {
                if (char.IsAsciiDigit(s[j])) digit = true;
                if (s[j] is '/' or '\\' or '@') sep = true;
                j++;
            }

            var word = s[i..j];
            if (digit && !sep) Star(sb);
            else if (digit) Path(sb, word);
            else if (word.Length >= 32 && IsHex(word)) Star(sb);
            else sb.Append(word);
            i = j;
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>/api/orders/9312/items → /api/orders/&lt;*&gt;/items. Uç nokta bilgisi kaybolmaz.</summary>
    private static void Path(StringBuilder sb, ReadOnlySpan<char> w)
    {
        var start = 0;
        for (var i = 0; i <= w.Length; i++)
        {
            if (i < w.Length && w[i] is not ('/' or '\\')) continue;
            var seg = w[start..i];
            var version = seg.Length is > 1 and <= 3 && seg[0] is 'v' && char.IsAsciiDigit(seg[1]); // /v1/ kalıbın parçasıdır
            if (seg.ContainsAnyInRange('0', '9') && !version) Star(sb); else sb.Append(seg);
            if (i < w.Length) sb.Append(w[i]);
            start = i + 1;
        }
    }

    private static void Star(StringBuilder sb)
    {
        // "<*> <*> <*>" gibi listeler tek yıldıza iner; öğe sayısı kalıbı değiştirmez
        var n = sb.Length;
        if (n >= 4 && sb[n - 1] is ' ' or ',' && sb[n - 2] == '>' && sb[n - 3] == '*') { sb.Length = n - 1; return; }
        if (n >= 5 && sb[n - 1] == ' ' && sb[n - 2] == ',' && sb[n - 3] == '>' && sb[n - 4] == '*') { sb.Length = n - 2; return; }
        if (n >= 3 && sb[n - 1] == '>' && sb[n - 2] == '*') return;
        sb.Append("<*>");
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '/' or '\\';
    private static bool IsInner(char c) => c is '-' or '.' or ':' or '@' or '+' or '%' or '#' or ',';
    private static bool IsHex(ReadOnlySpan<char> w) { foreach (var c in w) if (!char.IsAsciiHexDigit(c) && c != '-') return false; return true; }
}

/// <summary>
/// Kalıp sayısını servis başına sınırlar. Sınır aşılınca kayıt kaybolmaz; "diğer" kalıbına bağlanır ve sayılır.
/// </summary>
public sealed class PatternLimiter(int perService)
{
    public const ulong OtherId = 0;
    private readonly int _perService = perService;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentDictionary<ulong, byte>> _seen = new();
    private long _overflow;
    private long _resetAt = Environment.TickCount64;

    public long Overflow => Interlocked.Read(ref _overflow);

    public bool Admit(string project, string service, ulong id)
    {
        // Saatte bir sıfırlanır: geçici bir gürültü, servisi kalıcı olarak "diğer"e düşürmesin
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _resetAt);
        if (now - last > 3_600_000 && Interlocked.CompareExchange(ref _resetAt, now, last) == last) _seen.Clear();
        var set = _seen.GetOrAdd(project + "|" + service, static _ => new());
        if (set.ContainsKey(id)) return true;
        if (set.Count < _perService) { set.TryAdd(id, 0); return true; }
        Interlocked.Increment(ref _overflow);
        return false;
    }
}
