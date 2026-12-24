using System.Text;

namespace LogServer.Sources;

/// <summary>İki metnin satır farkı, "git apply" komutunun okuduğu biçimde.</summary>
public static class LineDiff
{
    private const int Around = 3;
    private const long MaxCells = 4_000_000;
    // Son satırın sonunda satır başı yoksa git bunu ayrıca yazar; işaretli satır, sonu olan aynı satırdan farklı sayılır
    private const char Open = '\0';

    private static List<string> Lines(string s)
    {
        if (s.Length == 0) return [];
        var l = s.Split('\n').ToList();
        if (l[^1].Length == 0) l.RemoveAt(l.Count - 1); else l[^1] += Open;
        return l;
    }

    /// <summary>Fark yoksa boş döner. Yeni ya da silinen dosyada karşı taraf boş verilir.</summary>
    public static string Unified(string before, string after, string path)
    {
        List<string> a = Lines(before), b = Lines(after);
        var ops = Compare(a, b);
        if (!ops.Any(o => o.Kind != ' ')) return "";
        var sb = new StringBuilder();
        sb.Append(before.Length == 0 ? "--- /dev/null\n" : $"--- a/{path}\n").Append(after.Length == 0 ? "+++ /dev/null\n" : $"+++ b/{path}\n");
        for (var i = 0; i < ops.Count;)
        {
            if (ops[i].Kind == ' ') { i++; continue; }
            var start = Math.Max(0, i - Around);
            var end = i;
            // Aradaki ortak satırlar iki parçanın çevresini doldurmuyorsa tek parça olur
            for (var k = i; k < ops.Count && k - end <= Around * 2; k++) if (ops[k].Kind != ' ') end = k;
            end = Math.Min(ops.Count - 1, end + Around);
            var part = ops.GetRange(start, end - start + 1);
            int olds = part.Count(o => o.Kind != '+'), news = part.Count(o => o.Kind != '-');
            sb.Append($"@@ -{(olds == 0 ? part[0].Old : part[0].Old + 1)},{olds} +{(news == 0 ? part[0].New : part[0].New + 1)},{news} @@\n");
            foreach (var o in part) sb.Append(o.Kind).Append(o.Text.TrimEnd(Open)).Append('\n').Append(o.Text.EndsWith(Open) ? "\\ No newline at end of file\n" : "");
            i = end + 1;
        }

        return sb.ToString();
    }

    /// <param name="Old">Bu satırdan önce eski metinde kaç satır geçildi; New de yeni metin için.</param>
    private readonly record struct Op(char Kind, string Text, int Old, int New);

    private static List<Op> Compare(List<string> a, List<string> b)
    {
        int head = 0, tail = 0;
        while (head < a.Count && head < b.Count && a[head] == b[head]) head++;
        while (tail < a.Count - head && tail < b.Count - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
        int n = a.Count - head - tail, m = b.Count - head - tail, i = 0, j = 0;
        var ops = new List<Op>(a.Count + m);
        void Same() { ops.Add(new(' ', a[i], i, j)); i++; j++; }
        void Drop() { ops.Add(new('-', a[i], i, j)); i++; }
        void Put() { ops.Add(new('+', b[j], i, j)); j++; }
        while (i < head) Same();
        if (n > 0 && m > 0 && (long)n * m <= MaxCells)
        {
            // En uzun ortak satır dizisi; çok büyük farkta aradaki bölüm bütünüyle değişmiş sayılır
            var t = new int[n + 1, m + 1];
            for (var x = n - 1; x >= 0; x--) for (var y = m - 1; y >= 0; y--) t[x, y] = a[head + x] == b[head + y] ? t[x + 1, y + 1] + 1 : Math.Max(t[x + 1, y], t[x, y + 1]);
            while (i < head + n && j < head + m) if (a[i] == b[j]) Same(); else if (t[i - head + 1, j - head] >= t[i - head, j - head + 1]) Drop(); else Put();
        }

        while (i < head + n) Drop();
        while (j < head + m) Put();
        while (i < a.Count) Same();
        return ops;
    }
}
