using System.Text.Json;

namespace LogServer.Monitors;

/// <summary>
/// Uptime Kuma'nın JSON yedeğini bizim isteklerimize çevirir. Karşılığı olmayan sessizce atılmaz: her kayıt için ne eksik kaldığı kısa kodlarla döner,
/// metnini arayüz yazar. Sonuç, elle eklenen yoklamayla aynı denetimlerden geçer.
/// </summary>
internal static class Kuma
{
    public const int Most = 1000;

    /// <param name="Notes">Eksik kalanlar. Job ve Check boşsa ilki neden alınmadığını söyler.</param>
    public sealed record Item(string Name, string Type, List<string> Notes, MonitorEndpoints.HeartbeatRequest? Job = null, MonitorEndpoints.UptimeRequest? Check = null);

    /// <exception cref="ArgumentException">import_invalid, import_too_many</exception>
    public static List<Item> Read(JsonElement backup, string? project, string? service, string[]? channels)
    {
        // Yarım bırakılmış kaçış ("\ud800") geçerli JSON sayılır ama metin olarak okunamaz
        try { return All(backup, project, service, channels); }
        catch (InvalidOperationException) { throw new ArgumentException("import_invalid"); }
    }

    private static List<Item> All(JsonElement backup, string? project, string? service, string[]? channels)
    {
        if (backup.ValueKind != JsonValueKind.Object || !backup.TryGetProperty("monitorList", out var list) || list.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object)) throw new ArgumentException("import_invalid");
        // Yeni sürümler listeyi kimlikten kayda sözlük olarak da yazabiliyor
        var all = (list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : list.EnumerateObject().Select(x => x.Value)).Where(x => x.ValueKind == JsonValueKind.Object).Take(Most + 1).ToList();
        if (all.Count > Most) throw new ArgumentException("import_too_many");
        var groups = all.Where(x => S(x, "type") == "group").GroupBy(x => N(x, "id")).ToDictionary(g => g.Key, g => S(g.First(), "name"));
        return [.. all.Where(x => S(x, "type") != "group").Select(x => One(x, groups, project, service, channels))];
    }

    private static Item One(JsonElement x, Dictionary<double, string> groups, string? project, string? service, string[]? channels)
    {
        var (type, notes) = (S(x, "type"), new List<string>());
        var name = Plain(S(x, "name"), 100) is { Length: > 0 } n ? n : type;
        Item Skip(string why) => new(name, type, [why]);
        var tags = new List<string>();
        if (x.TryGetProperty("parent", out _) && groups.TryGetValue(N(x, "parent"), out var group)) tags.Add(group);
        if (x.TryGetProperty("tags", out var ts) && ts.ValueKind == JsonValueKind.Array) foreach (var t in ts.EnumerateArray()) if (t.ValueKind == JsonValueKind.Object) tags.Add(S(t, "value") is { Length: > 0 } v ? $"{S(t, "name")}: {v}" : S(t, "name"));
        string[] kept = [.. tags.Select(t => Plain(t.Replace(',', ' '), 40)).Where(t => t.Length > 0).Distinct().Take(10)];
        var (on, seconds) = (!x.TryGetProperty("active", out _) || B(x, "active"), N(x, "interval") is > 0 and var i ? i : 60);
        if (type == "push")
        {
            var every = (int)Math.Clamp(Math.Ceiling(seconds / 60), 1, 60 * 24 * 31);
            return new(name, type, ["address"], new(name, on, project, service, "", channels, false, every, "", "", Math.Clamp(every / 10, 1, 60), 0, kept));
        }

        if (B(x, "upsideDown")) return Skip("upside_down");
        if (B(x, "invertKeyword")) return Skip("inverted");
        if (seconds is < 30 or > 3600) notes.Add("interval");
        if (N(x, "proxyId") > 0) notes.Add("proxy");
        if (x.TryGetProperty("conditions", out var cond) && (cond.ValueKind == JsonValueKind.Array ? cond.GetArrayLength() > 0 : cond.ValueKind == JsonValueKind.String && cond.GetString() is not ("" or "[]"))) notes.Add("conditions");
        var (kind, url) = ("", "");
        var c = new MonitorEndpoints.UptimeRequest(name, "", on, project, service, "", channels, false, "", "GET", "200-299", "", (int)Math.Clamp(N(x, "timeout") is > 0 and var wait ? wait : 10, 1, 30), (int)Math.Clamp(seconds, 30, 3600), 0, false, kept);
        string Place(string port) => S(x, "hostname") is var h && h.Contains(':') && !h.StartsWith('[') ? $"[{h}]:{port}" : $"{h}:{port}";
        try
        {
            switch (type)
            {
                case "http" or "keyword" or "json-query" or "websocket-upgrade":
                    (kind, url) = (type == "websocket-upgrade" ? "ws" : "http", S(x, "url"));
                    var codes = x.TryGetProperty("accepted_statuscodes", out var ac) && ac.ValueKind == JsonValueKind.Array ? string.Join(", ", ac.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString())) : "";
                    var method = S(x, "method").ToUpperInvariant();
                    c = c with { Method = method.Length > 0 ? method : "GET", Expect = codes.Length > 0 ? codes : "200-299", AnyCert = B(x, "ignoreTls"), CertDays = B(x, "expiryNotification") ? 14 : 0, Contains = type == "keyword" ? S(x, "keyword") : "", Body = S(x, "body"), Headers = Headers(S(x, "headers")) };
                    if (S(x, "authMethod") is "" or "basic") { if (S(x, "basic_auth_user") is { Length: > 0 } user) c = c with { User = user, Password = S(x, "basic_auth_pass") }; }
                    else notes.Add("auth");
                    if (type == "json-query")
                    {
                        if (S(x, "jsonPathOperator") is not ("" or "==")) return Skip("json");
                        try { Checker.Steps(S(x, "jsonPath")); } catch (ArgumentException) { return Skip("json"); }
                        c = c with { JsonPath = S(x, "jsonPath"), JsonValue = S(x, "expectedValue") };
                    }

                    break;
                case "port": (kind, url) = ("tcp", Place(S(x, "port"))); break;
                case "ping": (kind, url) = ("ping", S(x, "hostname")); break;
                case "dns":
                    (kind, url) = ("dns", S(x, "hostname"));
                    var server = S(x, "dns_resolve_server").Split(',')[0].Trim();
                    c = c with { Record = S(x, "dns_resolve_type") is { Length: > 0 } r ? r : "A", Resolver = server.Length == 0 ? "" : N(x, "port") is > 0 and not 53 and var p ? $"{server}:{p}" : server };
                    break;
                case "postgres" or "mysql" or "sqlserver" or "redis" or "mongodb" or "rabbitmq":
                    kind = type;
                    var text = S(x, "databaseConnectionString");
                    if (type == "rabbitmq") { text = x.TryGetProperty("rabbitmqNodes", out var nodes) ? nodes.ValueKind == JsonValueKind.Array && nodes.GetArrayLength() > 0 ? nodes[0].ToString() : nodes.ToString().Trim('[', ']', '"', ' ').Split('"')[0] : ""; notes.Add("port"); }
                    if (Host(type, text) is not { } at) return Skip("connection");
                    url = at;
                    notes.Add("login");
                    break;
                default: return Skip("type");
            }
        }
        catch (Exception e) when (e is JsonException or UriFormatException) { return Skip("connection"); }

        return new(name, type, notes, null, c with { Kind = kind, Url = url });
    }

    /// <summary>Bağlantı metnindeki sunucu ve kapı; kullanıcı ve parola alınmaz.</summary>
    internal static string? Host(string kind, string text)
    {
        text = text.Trim();
        if (kind == "sqlserver" && !text.Contains("://", StringComparison.Ordinal))
        {
            var v = text.Split(';').Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && p[0].Trim().ToLowerInvariant() is "server" or "data source" or "address" or "addr").Select(p => p[1].Trim()).FirstOrDefault() ?? "";
            if (v.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) v = v[4..];
            return v.Length == 0 || v.Contains('\\') ? null : v.Replace(',', ':');
        }

        var i = text.IndexOf("://", StringComparison.Ordinal);
        if (i < 0 || text.StartsWith("mongodb+srv", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = text[(i + 3)..].Split('/', '?')[0];
        rest = rest[(rest.LastIndexOf('@') + 1)..].Split(',')[0];
        // RabbitMQ'da yazan, yönetim arayüzünün kapısıdır
        if (kind == "rabbitmq" && rest.LastIndexOf(':') is > 0 and var colon && !rest.EndsWith(']')) rest = rest[..colon];
        return rest.Length > 0 ? rest : null;
    }

    private static string Headers(string json)
    {
        if (json.Trim().Length == 0) return "";
        using var d = JsonDocument.Parse(json);
        return d.RootElement.ValueKind == JsonValueKind.Object ? string.Join('\n', d.RootElement.EnumerateObject().Select(p => $"{p.Name}: {p.Value}")) : "";
    }

    private static string Plain(string v, int max) { v = new string([.. v.Select(ch => char.IsControl(ch) ? ' ' : ch)]).Trim(); return v.Length > max ? v[..max].TrimEnd() : v; }
    private static string S(JsonElement x, string k) => x.TryGetProperty(k, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString()!, JsonValueKind.Number => v.GetRawText(), _ => "" } : "";
    private static double N(JsonElement x, string k) => double.TryParse(S(x, k), System.Globalization.CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : 0;
    private static bool B(JsonElement x, string k) => x.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || S(x, k) is "1" or "true");
}
