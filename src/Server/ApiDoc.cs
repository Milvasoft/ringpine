using LogServer.Access;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace LogServer;

/// <summary>Uçlardan üretilen OpenAPI 3.1 belgesi. Elle yazılan yalnızca en çok kullanılan çağrıların açıklamasıdır; uç eklenince belgeye kendiliğinden girer.</summary>
public static class ApiDoc
{
    public const string Path = "/api/openapi.json";
    private static readonly Dictionary<string, (string Summary, string Description)> Main = new()
    {
        ["GET /api/search"] = ("Search logs", "Newest first. `query` uses the search language of the UI. `from` and `to` take a time or an age such as `15m`, `2h` or `7d`. Send the returned `cursor` back for the following page."),
        ["GET /api/tail"] = ("Follow new logs", "Server-sent events. At most 200 lines a second are sent; the rest are counted."),
        ["GET /api/logs/{id}"] = ("One log line", "All fields of one line."),
        ["GET /api/incident"] = ("Incident packet", "A short summary for a time window: new and growing error patterns, sample lines, deploys. Small enough to hand to a model."),
        ["GET /api/export"] = ("Download logs", "Streams `csv` or `ndjson`."),
        ["POST /api/deploys"] = ("Record a deploy", "Marks a version on the charts and is used to find what broke."),
        ["GET /api/system"] = ("State of the server", "Counters, queue, storage and database state."),
        ["GET /api/settings/file"] = ("Export settings", "Dashboards, rules, saved searches, roles and the rest as one JSON file without secrets. Accepts a settings key."),
        ["POST /api/settings/file"] = ("Compare or import settings", "Without `apply: true` nothing is written and the answer says what would change. Accepts a settings key."),
        ["POST /api/events"] = ("Send logs", "Newline-delimited JSON. A 2xx answer means the lines are on disk."),
    };

    public static void Add(IServiceCollection services) => services.AddOpenApi(o =>
    {
        o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
        // Yakalayıcı yollar ve MCP belgeye girmez
        o.ShouldInclude = d => d.RelativePath is { } p && !p.Contains("{*") && !p.StartsWith("mcp", StringComparison.Ordinal) && (p.StartsWith("api/", StringComparison.Ordinal) || Main.ContainsKey($"{d.HttpMethod} /{p}"));
        o.AddOperationTransformer((op, x, _) =>
        {
            var path = "/" + x.Description.RelativePath;
            if (Main.TryGetValue($"{x.Description.HttpMethod} {path}", out var m)) (op.Summary, op.Description) = m;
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
