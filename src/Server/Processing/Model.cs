using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;

namespace LogServer.Processing;

/// <summary>Gelen satıra kabul edilirken uygulanan işlem. Kurallar sırayla çalışır, her biri bir öncekinin sonucunu görür.</summary>
/// <param name="Order">Küçük olan önce çalışır.</param>
/// <param name="Project">Boş (null): bütün projeler.</param>
/// <param name="Service">"odeme-*" gibi ön ek olabilir. Boş: hepsi.</param>
/// <param name="Query">Arama dilinde ek koşul.</param>
/// <param name="Kind">extract: metinden alan çıkarır. drop: atar ya da bir kısmını tutar. field: alanı değiştirir. mask: gizler. metric: sayar.</param>
/// <param name="Method">extract: regex, grok, logfmt, json. field: set, rename, copy, remove.</param>
/// <param name="Field">extract: okunan alan. field: işlem gören alan.</param>
/// <param name="To">rename ve copy: yeni alan. set: değer. extract: çıkan adların ön eki. mask: takma adın başı. metric: metriğin adı.</param>
/// <param name="Pattern">extract ve mask: desen.</param>
/// <param name="Keep">drop: tutulacak yüzde.</param>
/// <param name="Fields">mask: gizlenecek alanlar. metric: ayrı ayrı sayılacak alanlar.</param>
public sealed record ProcessingRule(string Id, string Name, bool Enabled, int Order, string Kind, string? Project = null, string Service = "", string Env = "", string[]? Levels = null, string Query = "",
    string Method = "", string Field = "", string To = "", string Pattern = "", double Keep = 0, string[]? Fields = null)
{
    public const int Max = 100, MaxFields = 20, MaxLabels = 5;
    private static readonly string[] Writable = ["level", "service", "env", "host", "version", "commit", "message", "trace_id", "span_id", "exception", "exception_type", "duration_ms"];
    /// <summary>Her satırda bulunması gereken alanlar: değeri değişir ama silinemez.</summary>
    private static readonly string[] Always = ["level", "service", "message"];

    /// <summary>Denetler ve sadeleştirir: seçilen işleme ait olmayan alanlar boşaltılır.</summary>
    public ProcessingRule Checked()
    {
        var levels = (Levels ?? []).Distinct().ToArray();
        if (levels.Any(l => !QueryLang.Levels.Contains(l))) throw new ArgumentException("processing_level");
        var x = this with { Name = AccessEndpoints.Required(AccessEndpoints.Text(Name, 100), "name_required"), Service = AccessEndpoints.Text(Service, 200), Env = AccessEndpoints.Text(Env, 200), Levels = levels, Query = AccessEndpoints.Text(Query, 2000), Method = "", Field = "", To = "", Pattern = "", Keep = 0, Fields = [] };
        var field = AccessEndpoints.Text(Field, 200);
        var to = AccessEndpoints.Text(To, 200);
        var pattern = Pattern?.Trim() ?? "";
        if (pattern.Length > 2000 || pattern.Any(char.IsControl)) throw new ArgumentException("processing_pattern_long");
        string[] Names(int max) { var l = (Fields ?? []).Select(f => AccessEndpoints.Text(f, 200)).Where(f => f.Length > 0).Distinct().ToArray(); return l.Length > max ? throw new ArgumentException("processing_too_many_fields") : l; }
        switch (Kind)
        {
            case "extract":
                if (Method is not ("regex" or "grok" or "logfmt" or "json")) throw new ArgumentException("processing_method");
                if (Method is "regex" or "grok" && pattern.Length == 0) throw new ArgumentException("processing_pattern_required");
                x = x with { Method = Method, Field = field.Length == 0 ? "message" : field, To = to, Pattern = Method is "regex" or "grok" ? pattern : "" };
                break;
            case "drop":
                if (!double.IsFinite(Keep) || Keep is < 0 or >= 100) throw new ArgumentException("processing_keep");
                x = x with { Keep = Math.Round(Keep, 2) };
                break;
            case "field":
                if (Method is not ("set" or "rename" or "copy" or "remove")) throw new ArgumentException("processing_method");
                if (field.Length == 0) throw new ArgumentException("processing_field_required");
                if (Method != "remove" && to.Length == 0) throw new ArgumentException(Method == "set" ? "processing_value_required" : "processing_field_required");
                if (Method is "rename" or "remove" && QueryLang.Column(field) is { } gone && Always.Contains(gone)) throw new ArgumentException("processing_field_fixed");
                foreach (var name in Method switch { "set" or "remove" => new[] { field }, "rename" => [field, to], _ => [to] }) if (QueryLang.Column(name) is { } c && !Writable.Contains(c)) throw new ArgumentException("processing_field_readonly");
                if (Method == "set" && QueryLang.Column(field) == "level" && Lines.Level(to) is null) throw new ArgumentException("processing_level");
                if (Method is "rename" or "copy" && Lines.Same(field, to)) throw new ArgumentException("processing_field_same");
                x = x with { Method = Method, Field = field, To = Method == "remove" ? "" : to };
                break;
            case "mask":
                var names = Names(MaxFields);
                if (names.Length == 0 && pattern.Length == 0) throw new ArgumentException("processing_mask_what");
                if (names.Any(n => QueryLang.Column(n) is { } c && (!Writable.Contains(c) || c is "level" or "service" or "duration_ms"))) throw new ArgumentException("processing_field_readonly");
                var label = to.Length == 0 ? "masked" : to;
                if (label.Length > 20 || !label.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) throw new ArgumentException("processing_label");
                x = x with { Pattern = pattern, Fields = names, To = label };
                break;
            case "metric":
                if (to.Length == 0 || !(char.IsAsciiLetter(to[0]) || to[0] == '_') || !to.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' or '/' or ':')) throw new ArgumentException("processing_metric_name");
                x = x with { To = to, Fields = Names(MaxLabels) };
                break;
            default: throw new ArgumentException("processing_kind");
        }

        _ = new Compiled(x, live: false); // sorgu ya da desen bozuksa nedeniyle birlikte burada döner
        return x;
    }
}
