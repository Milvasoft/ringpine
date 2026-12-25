using System.Text.RegularExpressions;

namespace LogServer.Access;

/// <summary>Logların ait olduğu bölüm: müşteri, ürün ya da takım. Hazır projenin veritabanındaki adı boştur.</summary>
public sealed partial record Project(string Id, string Name, string Description, DateTime Created)
{
    /// <summary>Adreste ve aramada hazır projeyi anlatan ad; boş değer "hepsi" demek olduğu için gerekir.</summary>
    public const string DefaultName = "default";
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")] public static partial Regex IdFormat();
    public static string Stored(string id) => id == DefaultName ? "" : id;
    public static string Shown(string id) => id.Length == 0 ? DefaultName : id;
}

/// <param name="Project">Proje kimliği; boş: hazır proje, "*": hepsi.</param>
/// <param name="Services">Servis adları; "odeme-*" gibi ön ek olabilir. Boşsa projenin bütün servisleri.</param>
public sealed record Limit(string Project, string[] Services);

/// <summary>Hangi projelerin ve servislerin loglarının okunabileceği. Her okuma sorgusuna süzgeç olarak girer.</summary>
public sealed class Scope(Limit[]? limits)
{
    public static readonly Scope All = new(null);
    /// <summary>null: sınır yok. Boş: hiçbir şey.</summary>
    public Limit[]? Limits { get; } = limits;

    public static Scope Of(string project) => new([new(project, [])]);

    /// <summary>Kapsamı tek projeye daraltır; genişletemez.</summary>
    public Scope Within(string project) => new(Limits is null ? [new(project, [])] : [.. Limits.Where(l => l.Project == "*" || l.Project == project).Select(l => l with { Project = project })]);

    /// <summary>Verilen projelere daraltır.</summary>
    public Scope Within(IReadOnlyCollection<string> projects) => new([.. projects.Distinct().SelectMany(p => Within(p).Limits!)]);

    public bool Allows(string project, string service) => Limits is null || Limits.Any(l => (l.Project == "*" || l.Project == project) && (l.Services.Length == 0 || l.Services.Any(s => Match(s, service))));

    /// <summary>Diğer kapsamın tamamı bunun içinde mi? Emin olunamayan durumda "hayır" der.</summary>
    public bool Covers(Scope other) => Limits is null || (other.Limits is not null && other.Limits.All(o => Limits.Any(l => (l.Project == "*" || l.Project == o.Project) && (l.Services.Length == 0 || (o.Services.Length > 0 && o.Services.All(x => l.Services.Any(s => Match(s, x))))))));

    private static bool Match(string pattern, string service) => pattern.EndsWith('*') ? service.StartsWith(pattern[..^1], StringComparison.Ordinal) : pattern == service;

    /// <summary>SQL süzgeci. Değerler parametre olarak <paramref name="args"/> içine yazılır.</summary>
    public string Sql(Dictionary<string, object> args)
    {
        if (Limits is null) return "1";
        if (Limits.Length == 0) return "0";
        string P(object v, string type) { var n = "sc" + args.Count; args[n] = v; return $"{{{n}:{type}}}"; }
        return "(" + string.Join(" OR ", Limits.Select(l =>
        {
            var parts = new List<string>();
            if (l.Project != "*") parts.Add($"project = {P(l.Project, "String")}");
            if (l.Services.Length > 0)
            {
                var names = l.Services.Where(s => !s.EndsWith('*')).ToList();
                var any = l.Services.Where(s => s.EndsWith('*')).Select(s => $"startsWith(service, {P(s[..^1], "String")})").ToList();
                if (names.Count > 0) any.Insert(0, $"service IN {P(names, "Array(String)")}");
                parts.Add("(" + string.Join(" OR ", any) + ")");
            }

            return parts.Count == 0 ? "1" : "(" + string.Join(" AND ", parts) + ")";
        })) + ")";
    }
}
