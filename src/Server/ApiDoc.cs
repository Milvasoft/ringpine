using LogServer.Access;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace LogServer;

/// <summary>Uçlardan üretilen OpenAPI 3.1 belgesi. Elle yazılan yalnızca ApiDoc.txt içindeki açıklamalardır; uç eklenince belgeye kendiliğinden girer.</summary>
public static class ApiDoc
{
    public const string Path = "/api/openapi.json";
    /// <summary>"GET /api/x" → özet ve ayrıntı. Belge de MCP araçları da buradan okur.</summary>
    internal static readonly Dictionary<string, (string Summary, string Details)> Texts = Load();

    private static Dictionary<string, (string, string)> Load()
    {
        using var r = new StreamReader(typeof(ApiDoc).Assembly.GetManifestResourceStream("ApiDoc.txt")!);
        return r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l[0] != '#').Select(l => l.Split(" | ", 3)).ToDictionary(p => p[0], p => (p[1], p.Length > 2 ? p[2] : ""));
    }

    public static void Add(IServiceCollection services) => services.AddOpenApi(o =>
    {
        o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
        // Yakalayıcı yollar, MCP ve sentry-cli'nin konuştuğu uçlar belgeye girmez
        o.ShouldInclude = d => d.RelativePath is { } p && !p.Contains("{*") && !p.StartsWith("mcp", StringComparison.Ordinal) && !p.StartsWith("api/0", StringComparison.Ordinal) && p.StartsWith("api/", StringComparison.Ordinal);
        // Farklı sınıflarda aynı adı taşıyan istekler (RuleRequest gibi) belgede birbirinin yerine geçmesin
        o.CreateSchemaReferenceId = t => OpenApiOptions.CreateDefaultSchemaReferenceId(t) is not { } id ? null : t.Type.DeclaringType is { } outer ? outer.Name.Replace("Endpoints", "") + id : id;
        o.AddOperationTransformer((op, x, _) =>
        {
            var path = "/" + x.Description.RelativePath;
            if (Texts.TryGetValue($"{x.Description.HttpMethod} {path}", out var m)) (op.Summary, op.Description) = m;
            var need = x.Description.ActionDescriptor.EndpointMetadata.OfType<Need>().FirstOrDefault();
            var note = need is { Permission: { } p } ? $"Needs the permission `{p}`." : need is not null ? "Any signed-in user or key." : "";
            if (note.Length > 0) op.Description = string.IsNullOrEmpty(op.Description) ? note : op.Description + "\n\n" + note;
            op.Responses ??= [];
            if (need is not null) { op.Responses.TryAdd("401", new OpenApiResponse { Description = "Not signed in, or the key is not valid." }); op.Responses.TryAdd("403", new OpenApiResponse { Description = "The permission is missing." }); }
            if (path.StartsWith("/api/auth", StringComparison.Ordinal)) op.Security = [];
            return Task.CompletedTask;
        });
        o.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info = new() { Title = Settings.Brand + " API", Version = typeof(Settings).Assembly.GetName().Version!.ToString(3), Description = "Errors come as `{ \"error\": \"code\" }` with a 4xx or 5xx status. Times are UTC." };
            doc.Servers = []; // adres, belgeyi isteyenin bağlandığı sunucudur
            doc.Components ??= new();
            doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                ["key"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "An API key from the Connect page, sent as `Authorization: Bearer <key>`. `X-Api-Key: <key>` works too." },
                ["session"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = Guard.Cookie, Description = "The session cookie of the UI." },
            };
            doc.Security = [new() { [new OpenApiSecuritySchemeReference("key", doc)] = [] }, new() { [new OpenApiSecuritySchemeReference("session", doc)] = [] }];
            return Task.CompletedTask;
        });
    });

    public static void Map(WebApplication app) => app.MapOpenApi(Path).Need(null);
}
