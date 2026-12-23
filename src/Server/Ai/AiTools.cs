using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace LogServer.Ai;

/// <summary>
/// Sohbetin kullandığı araçlar: MCP'dekilerin yalnızca okuyanları. İsteğin kendi hizmetlerinden kurulduğu için
/// soran kişinin kapsamı dışına çıkamaz; yazan araçlar listeye hiç girmez.
/// </summary>
public sealed class AiTools(IServiceProvider request)
{
    private const int MaxOutput = 24_000;
    private static readonly Dictionary<string, MethodInfo> Methods = typeof(McpTools).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is { ReadOnly: true }).ToDictionary(m => m.GetCustomAttribute<McpServerToolAttribute>()!.Name!);
    public static readonly IReadOnlyList<ToolSpec> Specs = [.. Methods.Select(m => new ToolSpec(m.Key, m.Value.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "", Schema(m.Value)))];
    private readonly McpTools _tools = ActivatorUtilities.CreateInstance<McpTools>(request);

    private static IEnumerable<ParameterInfo> Inputs(MethodInfo m) => m.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken));

    private static Type Kind(ParameterInfo p) => Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;

    private static JsonElement Schema(MethodInfo m) => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = Inputs(m).ToDictionary(p => p.Name!, p =>
        {
            var x = new Dictionary<string, object> { ["type"] = Kind(p) == typeof(int) ? "integer" : Kind(p) == typeof(bool) ? "boolean" : "string" };
            if (p.GetCustomAttribute<DescriptionAttribute>() is { } d) x["description"] = d.Description;
            return x;
        }),
        required = Inputs(m).Where(p => !p.HasDefaultValue).Select(p => p.Name!).ToArray(),
    });

    /// <summary>Modelin yazdığı değerleri denetler. Hata cümlesi modele gider, o da düzeltip yeniden dener.</summary>
    public static (object?[]? Values, string Error) Bind(string name, string json)
    {
        if (!Methods.TryGetValue(name, out var m)) return (null, "There is no tool with this name.");
        JsonElement e;
        try { e = JsonSerializer.Deserialize<JsonElement>(json.Length == 0 ? "{}" : json); }
        catch (JsonException) { return (null, "INVALID_JSON: the arguments are not valid JSON."); }
        if (e.ValueKind != JsonValueKind.Object) return (null, "INVALID_JSON: the arguments must be an object.");
        var names = Inputs(m).Select(p => p.Name!).ToHashSet();
        if (e.EnumerateObject().FirstOrDefault(p => !names.Contains(p.Name)) is { Value.ValueKind: not JsonValueKind.Undefined } odd) return (null, $"Unknown argument '{(odd.Name.Length > 40 ? odd.Name[..40] : odd.Name)}'. Known: {string.Join(", ", names)}.");
        var values = new List<object?>();
        foreach (var p in m.GetParameters())
        {
            if (p.ParameterType == typeof(CancellationToken)) { values.Add(null); continue; }
            if (!e.TryGetProperty(p.Name!, out var v) || v.ValueKind == JsonValueKind.Null)
            {
                if (!p.HasDefaultValue) return (null, $"The argument '{p.Name}' is required.");
                values.Add(p.DefaultValue);
                continue;
            }

            // Küçük modeller sayıyı metin, metni sayı olarak yazabiliyor
            var s = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
            if (v.ValueKind is JsonValueKind.Object or JsonValueKind.Array || s.Length > 4000) return (null, $"The argument '{p.Name}' has the wrong type.");
            if (Kind(p) == typeof(int)) { if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || Math.Abs(n) > 1_000_000) return (null, $"The argument '{p.Name}' must be a number."); values.Add((int)n); }
            else if (Kind(p) == typeof(bool)) { if (!bool.TryParse(s, out var b)) return (null, $"The argument '{p.Name}' must be true or false."); values.Add(b); }
            else values.Add(s);
        }

        return ([.. values], "");
    }

    public async Task<ToolAnswer> Run(ToolCall c, CancellationToken ct)
    {
        var (values, error) = Bind(c.Name, c.Arguments);
        if (values is null) return new(c.Id, error, true);
        values[^1] = ct;
        try
        {
            var text = await (Task<string>)Methods[c.Name].Invoke(_tools, values)!;
            return new(c.Id, Explain.Wrap("log_data", text.Length > MaxOutput ? text[..MaxOutput] + "\n(cut: the result was longer)" : text));
        }
        catch (McpException e) { return new(c.Id, e.Message, true); }
    }
}
