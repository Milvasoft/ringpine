using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;

namespace LogServer.Processing;

public enum Outcome { None, Matched, Dropped, Failed }

/// <summary>Bir kez hazırlanmış kural. Aynı anda birçok istekten kullanılır.</summary>
public sealed class Compiled
{
    /// <summary>Tek desenin tek metinde harcayabileceği en uzun süre.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(50);
    private const int Strikes = 5, Window = 10_000, Rest = 30_000;

    public ProcessingRule Rule { get; }
    private readonly Scope? _where;
    private readonly Func<LogEvent, bool>? _query;
    private readonly bool _stack;
    private readonly Regex? _regex;
    private readonly (int Group, string Name)[] _groups = [];
    private long _first, _until;
    private int _slow;

    /// <param name="live">Yanlışsa kural yalnızca denetleniyor ya da önizleniyordur; desen makine koduna çevrilmez.</param>
    public Compiled(ProcessingRule rule, bool live = true)
    {
        Rule = rule;
        if (rule.Service.Length > 0) _where = new([new("*", [rule.Service])]);
        _query = QueryLang.Match(rule.Query, out _stack);
        if (rule.Pattern.Length == 0) return;
        var (text, names) = rule.Method == "grok" ? Grok.Expand(rule.Pattern) : (rule.Pattern, []);
        const RegexOptions Common = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;
        try
        {
            // Geriye dönmeyen motorun süresi metnin uzunluğuyla orantılıdır; bakınma gibi desteklemediği yapılarda süre sınırı korur
            try { _regex = new(text, Common | RegexOptions.NonBacktracking, Limit); }
            catch (NotSupportedException) { _regex = new(text, Common | (live ? RegexOptions.Compiled : 0), Limit); }
        }
        catch (RegexParseException e) { throw new ArgumentException(e.Message.Replace(text, rule.Pattern)); }
        QueryLang.Warm(_regex);
        _groups = [.. _regex.GetGroupNumbers().Where(n => n > 0).Select(n => (n, _regex.GroupNameFromNumber(n))).Select(g => (g.n, names.GetValueOrDefault(g.Item2) ?? g.Item2))];
        if (rule.Kind == "extract" && _groups.Length == 0) throw new ArgumentException("processing_no_fields");
        if (rule.Kind != "mask") return;
        bool empty;
        try { empty = _regex.IsMatch(""); } catch (RegexMatchTimeoutException) { empty = false; }
        if (empty) throw new ArgumentException("processing_pattern_empty");
    }

    /// <summary>Satır kuralın baktığı proje, servis ve ortamdan mı?</summary>
    public bool Covers(LogEvent e) => (Rule.Project is null || Rule.Project == e.Project) && _where?.Allows(e.Project, e.Service) != false && (Rule.Env.Length == 0 || Rule.Env == e.Env);

    /// <summary>Kuralı satıra uygular. Hata veren ya da süreyi aşan kural satırı olduğu gibi bırakır; sık sık aşıyorsa bir süre hiç denenmez.</summary>
    public Outcome Apply(LogEvent e, Masker masker, int maxAttributes, Action<ProcessingRule, LogEvent>? count = null)
    {
        var r = Rule;
        if (!Covers(e) || r.Levels is { Length: > 0 } l && !l.Contains(e.Level)) return Outcome.None;
        // Ara verilen yalnızca desendir: alan adıyla gizleme desen istemez ve hiç durmaz
        var rest = Environment.TickCount64 < Interlocked.Read(ref _until);
        if (rest && r.Kind != "mask") return Outcome.Failed;
        try
        {
            if (_stack) StackParser.Fill(e);
            if (_query?.Invoke(e) == false) return Outcome.None;
            switch (r.Kind)
            {
                case "extract": return Extract(e, masker, maxAttributes) ? Outcome.Matched : Outcome.None;
                case "drop": return Keeps(e) ? Outcome.Matched : Outcome.Dropped;
                case "field": return Change(e, masker, maxAttributes) ? Outcome.Matched : Outcome.None;
                case "mask":
                    var any = Named(e, masker);
                    if (rest && _regex is not null) return Outcome.Failed;
                    return Mask(e, masker) || any ? Outcome.Matched : Outcome.None;
                default: count?.Invoke(r, e); return Outcome.Matched;
            }
        }
        catch (RegexMatchTimeoutException) { Slow(); return Outcome.Failed; }
        catch (Exception x) when (x is ArgumentException or InvalidOperationException or FormatException) { return Outcome.Failed; }
    }

    private void Slow()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _first) > Window) { Interlocked.Exchange(ref _first, now); Interlocked.Exchange(ref _slow, 0); }
        if (Interlocked.Increment(ref _slow) >= Strikes) Interlocked.Exchange(ref _until, now + Rest);
    }

    /// <summary>İstek kimliği varsa karar ondan çıkar: aynı isteğin bütün satırları, hangi serviste olursa olsun, birlikte kalır ya da gider.</summary>
    private bool Keeps(LogEvent e)
    {
        if (Rule.Keep <= 0) return false;
        var key = e.TraceId.Length > 0 ? PatternExtractor.Hash(e.TraceId) : e.Id != 0 ? PatternExtractor.Hash(e.Id.ToString()) : (ulong)Random.Shared.NextInt64();
        return key % 10_000 < Rule.Keep * 100;
    }

    /// <summary>
    /// Kuralın başka yere yazdığı değer. Asıl maskeleme gizli alanı adından tanır ve sunucu, ortam gibi sütunlara bakmaz;
    /// gizli bir alan ad değiştirince ya da değer böyle bir sütuna yazılınca açıkta kalmasın diye burada gizlenir.
    /// </summary>
    private static string Safe(string to, string v, bool secret, Masker masker) => secret ? masker.Custom("secret", v) : QueryLang.Column(to) is null or "message" or "exception" or "level" or "duration_ms" ? v : masker.Text(v);

    private bool Extract(LogEvent e, Masker masker, int max)
    {
        if (Lines.Get(e, Rule.Field) is not { } text) return false;
        var any = false;
        var secret = Masker.IsSecretKey(Rule.Field);
        void Put(string name, string value) => any |= Lines.Set(e, Rule.To + name, Safe(Rule.To + name, value, secret || Masker.IsSecretKey(name), masker), max);
        switch (Rule.Method)
        {
            case "logfmt": foreach (var (k, v) in Lines.LogFmt(text)) Put(k, v); return any;
            case "json": foreach (var (k, v) in Lines.JsonFields(text)) Put(k, v); return any;
        }

        var m = _regex!.Match(text);
        if (!m.Success) return false;
        foreach (var (n, name) in _groups) if (m.Groups[n] is { Success: true, Length: > 0 } g) Put(name, g.Value);
        return any;
    }

    private bool Change(LogEvent e, Masker masker, int max)
    {
        switch (Rule.Method)
        {
            case "set": return Lines.Set(e, Rule.Field, Rule.To, max);
            case "remove": if (Lines.Get(e, Rule.Field) is null) return false; Lines.Remove(e, Rule.Field); return true;
        }

        if (Lines.Get(e, Rule.Field) is not { } v) return false;
        var safe = Safe(Rule.To, v, Masker.IsSecretKey(Rule.Field), masker);
        if (Rule.Method == "copy") return Lines.Set(e, Rule.To, safe, max);
        // Yer dolu olsa da ad değişebilsin diye önce eskisi kaldırılır; yeni ad değeri kabul etmezse geri konur
        Lines.Remove(e, Rule.Field);
        if (Lines.Set(e, Rule.To, safe, max)) return true;
        Lines.Set(e, Rule.Field, v, max + 1);
        return false;
    }

    private static bool Same(string key, string name) => key.Equals(name, StringComparison.OrdinalIgnoreCase) || key.Length > name.Length && key[key.Length - name.Length - 1] == '.' && key.EndsWith(name, StringComparison.OrdinalIgnoreCase);

    private bool Named(LogEvent e, Masker masker)
    {
        var any = false;
        foreach (var name in Rule.Fields ?? [])
        {
            if (QueryLang.Column(name) is not null) { if (Lines.Get(e, name) is { } v && masker.Custom(Rule.To, v) is var x && x != v) { Lines.Set(e, name, x, int.MaxValue); any = true; } continue; }
            for (var i = 0; i < e.Attributes.Count; i++)
            {
                var a = e.Attributes[i];
                if (a.Value.Length == 0 || !Same(a.Key, name)) continue;
                var x = masker.Custom(Rule.To, a.Value);
                if (x != a.Value) { e.Attributes[i] = new(a.Key, x); any = true; }
            }
        }

        return any;
    }

    private bool Mask(LogEvent e, Masker masker)
    {
        var any = false;
        if (_regex is null) return any;
        string Hide(string s)
        {
            if (s.Length == 0) return s;
            var t = _regex.Replace(s, m => _groups.Length > 0 && m.Groups[_groups[0].Group] is { Success: true, Length: > 0 } g ? string.Concat(m.Value.AsSpan(0, g.Index - m.Index), masker.Custom(Rule.To, g.Value), m.Value.AsSpan(g.Index - m.Index + g.Length)) : masker.Custom(Rule.To, m.Value));
            if (t == s) return s;
            any = true;
            return t;
        }

        // Alanlar tek tek yazılır: biri süreyi aşarsa o ana kadar gizlenenler gizli kalır
        e.Message = Hide(e.Message);
        e.Template = Hide(e.Template);
        e.Exception = Hide(e.Exception);
        for (var i = 0; i < e.Attributes.Count; i++) { var a = e.Attributes[i]; var v = Hide(a.Value); if (!ReferenceEquals(v, a.Value)) e.Attributes[i] = new(a.Key, v); }
        return any;
    }

    /// <summary>Kuralın koşulu satırı kapsıyor mu? Sorulamayan koşul gizleme lehine sayılır.</summary>
    public bool Wants(LogEvent e)
    {
        if (!Covers(e) || Rule.Levels is { Length: > 0 } l && !l.Contains(e.Level)) return false;
        try { if (_stack) StackParser.Fill(e); return _query?.Invoke(e) != false; }
        catch (RegexMatchTimeoutException) { return true; }
    }

    /// <summary>İz adımlarının olayları (JSON); alanları satırla aynı adlarla, metni aynı desenle gizlenir.</summary>
    public string MaskEvents(string s, Masker masker)
    {
        if (Rule.Fields is { Length: > 0 } names)
            try
            {
                var any = false;
                var root = JsonNode.Parse(s);
                foreach (var x in root as JsonArray ?? [])
                    if (x?["attrs"] is JsonObject attrs)
                        foreach (var (k, v) in attrs.ToArray())
                            if (v is JsonValue j && j.TryGetValue<string>(out var old) && names.Any(n => Same(k, n)) && masker.Custom(Rule.To, old) is var now && now != old) { attrs[k] = now; any = true; }
                if (any) s = root!.ToJsonString(Json.Relaxed);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { }

        if (_regex is null || Environment.TickCount64 < Interlocked.Read(ref _until)) return s;
        var t = new LogEvent { Message = s };
        try { Mask(t, masker); } catch (RegexMatchTimeoutException) { Slow(); }
        return t.Message;
    }
}
