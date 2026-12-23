using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LogServer.Storage;
using Microsoft.AspNetCore.Mvc;

namespace LogServer.Access
{
    /// <summary>Kullanıcıları ve grupları kendisi gönderen dizin (Entra ID, Okta). Yalnızca kendi açtığı ya da bağlı girişle gelmiş hesapları görür ve değiştirir.</summary>
    /// <param name="Hash">Anahtarın özeti; kendisi saklanmaz.</param>
    /// <param name="Sso">Aynı dizinin giriş sağlayıcısı: dizinden gelen hesaba oradan girilir.</param>
    public sealed record ScimProvider(string Id, string Name, bool Enabled, string Hash, string Hint, DateTime Created, string DefaultRole, GroupRole[] Map, string Sso = "");
    public sealed record ScimGroup(string Id, string Provider, string Name, string ExternalId, string[] Members, DateTime Created, DateTime Updated);

    public sealed class ScimException(int code, string detail, string type = "") : Exception(detail) { public int Code => code; public string Type => type; }

    /// <summary>SCIM 2.0 (RFC 7643, 7644): Entra ID ve Okta'nın kullandığı kadarı.</summary>
    public static partial class Scim
    {
        private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User", GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group", Message = "urn:ietf:params:scim:api:messages:2.0:", Mime = "application/scim+json";
        public const int MostPerPage = 200;
        private static readonly SemaphoreSlim One = new(1, 1);

        // ---- süzgeç

        [GeneratedRegex("""^\s*(?:(?<a>[A-Za-z][\w.:$-]*)(?:\[\s*[A-Za-z]+\s+eq\s+"[^"]*"\s*\](?<s>\.[A-Za-z]+)?)?)\s+eq\s+(?:"(?<v>(?:[^"\\]|\\.)*)"|(?<v>true|false))\s*(?<more>\s+and\s+|$)""", RegexOptions.IgnoreCase)] private static partial Regex Term();
        /// <summary>İki ürünün gönderdiği biçim: "alan eq değer", gerekirse "and" ile birkaç tane. Alan adı küçük harfle döner.</summary>
        internal static List<(string Attribute, string Value)> Filter(string? filter)
        {
            var l = new List<(string, string)>();
            if (string.IsNullOrWhiteSpace(filter)) return l;
            if (filter.Length > 2000) throw new ScimException(400, "The filter is too long.", "invalidFilter");
            for (var rest = filter; ;)
            {
                var m = Term().Match(rest);
                if (!m.Success || l.Count >= 10) throw new ScimException(400, "Only 'attribute eq \"value\"' terms joined with 'and' are supported.", "invalidFilter");
                var a = m.Groups["a"].Value.ToLowerInvariant();
                if (a.StartsWith("urn:", StringComparison.Ordinal)) a = a[(a.LastIndexOf(':') + 1)..];
                l.Add((a + m.Groups["s"].Value.ToLowerInvariant(), Regex.Replace(m.Groups["v"].Value, @"\\(.)", "$1")));
                if (m.Groups["more"].Value.Trim().Length == 0) return l;
                rest = rest[m.Length..];
            }
        }

        private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        private static bool Matches(User u, string attribute, string v) => attribute switch
        {
            "username" => Same(u.UserName, v), "id" => u.Id == v, "externalid" => External(u) == v, "emails" or "emails.value" => Same(u.Email, v), "displayname" => Same(u.Name, v), "active" => u.Active == Same(v, "true"),
            _ => throw new ScimException(400, $"Filtering by {attribute} is not supported.", "invalidFilter"),
        };
        private static bool Matches(ScimGroup g, string attribute, string v) => attribute switch
        {
            "displayname" => Same(g.Name, v), "id" => g.Id == v, "externalid" => g.ExternalId == v, "members" or "members.value" => g.Members.Contains(v),
            _ => throw new ScimException(400, $"Filtering by {attribute} is not supported.", "invalidFilter"),
        };

        // ---- kullanıcının gelen alanları

        internal static string External(User u) => u.Scim.IndexOf('|') is >= 0 and var i ? u.Scim[(i + 1)..] : "";
        private static bool Owns(ScimProvider p, User u) => u.Scim.StartsWith(p.Id + "|", StringComparison.Ordinal);

        /// <summary>İstekte yazan alanlar; null olan yazılmamıştır ve değişmez.</summary>
        internal sealed class Draft
        {
            public string? UserName, External, Display, Formatted, Given, Family, Email;
            public bool? Active;

            public void Set(string path, JsonNode? v)
            {
                path = path.Trim();
                if (path.StartsWith(UserSchema + ":", StringComparison.OrdinalIgnoreCase)) path = path[(UserSchema.Length + 1)..];
                switch (path.ToLowerInvariant())
                {
                    case "active": Active = Bool(v); break;
                    case "username": UserName = Str(v); break;
                    case "externalid": External = Str(v); break;
                    case "displayname": Display = Str(v); break;
                    case "name.formatted": Formatted = Str(v); break;
                    case "name.givenname": Given = Str(v); break;
                    case "name.familyname": Family = Str(v); break;
                    case "name": if (v is JsonObject o) foreach (var (k, x) in o) Set("name." + k, x); break;
                    case "emails":
                        var all = v is JsonArray list ? list.ToList() : [v];
                        var pick = all.OfType<JsonObject>().OrderByDescending(e => Field(e, "primary") is { } x && Bool(x)).ThenByDescending(e => Str(Field(e, "type")) == "work").FirstOrDefault();
                        if (pick is not null) Email = Str(Field(pick, "value")); else if (all is [JsonValue plain]) Email = Str(plain); else if (all.Count == 0) Email = "";
                        break;
                    // emails[type eq "work"].value; başka türdeki adresler tutulmaz
                    case var p when p.StartsWith("emails[", StringComparison.Ordinal): if (p.Contains("\"work\"") || p.Contains("primary")) Email = Str(v is JsonObject x2 ? Field(x2, "value") : v); break;
                }
            }

            public void Read(JsonObject o) { foreach (var (k, v) in o) Set(k, v); }

            /// <summary>Ad ve soyad ayrı saklanmaz; yalnızca biri değişirse öteki eldeki addan alınır.</summary>
            public string? Name(string old)
            {
                if (Display is { Length: > 0 } || Formatted is { Length: > 0 }) return Display is { Length: > 0 } ? Display : Formatted;
                if (Given is null && Family is null) return null;
                var (g, f) = Split(old);
                return ((Given ?? g) + " " + (Family ?? f)).Trim();
            }
        }

        internal static (string Given, string Family) Split(string name) => name.LastIndexOf(' ') is > 0 and var i ? (name[..i], name[(i + 1)..]) : (name, "");
        private static JsonNode? Field(JsonObject o, string name) => o.FirstOrDefault(x => Same(x.Key, name)).Value;
        private static string Str(JsonNode? v) => v is null ? "" : v is JsonValue x ? x.TryGetValue<string>(out var s) ? s : x.ToJsonString() : throw new ScimException(400, "A text value was expected.", "invalidValue");
        // Entra eski biçiminde "False" diye metin gönderir
        private static bool Bool(JsonNode? v) => Str(v).ToLowerInvariant() switch { "true" => true, "false" => false, _ => throw new ScimException(400, "true or false was expected.", "invalidValue") };

        /// <summary>PATCH gövdesindeki işlemler: ad küçük harfle, yol boş olabilir.</summary>
        internal static List<(string Op, string Path, JsonNode? Value)> Operations(JsonObject body)
        {
            if (Field(body, "Operations") is not JsonArray l || l.Count is 0 or > 1000) throw new ScimException(400, "Operations are missing.", "invalidSyntax");
            return [.. l.Select(x => x is JsonObject o && Str(Field(o, "op")).ToLowerInvariant() is var op && (op is "add" or "replace" or "remove") ? (op, Str(Field(o, "path")), Field(o, "value")) : throw new ScimException(400, "op must be add, replace or remove.", "invalidSyntax"))];
        }

        internal static void Patch(Draft d, JsonObject body)
        {
            foreach (var (op, path, value) in Operations(body))
            {
                if (op == "remove") { if (path.Length == 0) throw new ScimException(400, "path is required.", "noTarget"); if (path.ToLowerInvariant() is var p && (p is "externalid" or "displayname" or "emails" or "name.givenname" or "name.familyname" || p.StartsWith("emails[", StringComparison.Ordinal))) d.Set(p.StartsWith("emails", StringComparison.Ordinal) ? "emails[type eq \"work\"].value" : p, ""); }
                else if (path.Length > 0) d.Set(path, value);
                else if (value is JsonObject o) d.Read(o);
                else throw new ScimException(400, "value must be an object when path is empty.", "invalidValue");
            }
        }

        [GeneratedRegex("""^members\[\s*value\s+eq\s+"([^"]+)"\s*\]$""", RegexOptions.IgnoreCase)] private static partial Regex OneMember();
        private static IEnumerable<string> Ids(JsonNode? v) => (v is JsonArray l ? l.ToList() : v is null ? [] : [v]).Select(x => Str(x is JsonObject o ? Field(o, "value") : x)).Where(x => x.Length > 0);
        internal static ScimGroup Patch(ScimGroup g, JsonObject body)
        {
            foreach (var (op, path, value) in Operations(body))
            {
                var parts = path.Length > 0 ? [(path, value)] : value is JsonObject o ? o.Select(x => (x.Key, x.Value)).ToArray() : throw new ScimException(400, "value must be an object when path is empty.", "invalidValue");
                foreach (var (name, v) in parts)
                {
                    if (OneMember().Match(name) is { Success: true } one) { if (op == "remove") g = g with { Members = [.. g.Members.Where(m => m != one.Groups[1].Value)] }; continue; }
                    switch (name.ToLowerInvariant())
                    {
                        case "members":
                            var ids = Ids(v).ToHashSet();
                            g = g with { Members = op == "add" ? [.. g.Members.Union(ids)] : op == "replace" ? [.. ids] : ids.Count == 0 ? [] : [.. g.Members.Where(m => !ids.Contains(m))] };
                            break;
                        case "displayname" when op != "remove": g = g with { Name = Str(v) }; break;
                        case "externalid": g = g with { ExternalId = op == "remove" ? "" : Str(v) }; break;
                    }
                }
            }

            return g;
        }

        /// <summary>Kişinin gruplarının verdiği roller; hiçbiri eşleşmezse sağlayıcının hazır rolü.</summary>
        internal static string[] Roles(ScimProvider p, IEnumerable<ScimGroup> groups, string user)
        {
            var mine = groups.Where(g => g.Provider == p.Id && g.Members.Contains(user)).ToList();
            var r = p.Map.Where(x => mine.Any(g => Same(g.Name, x.Group) || g.ExternalId.Length > 0 && Same(g.ExternalId, x.Group))).Select(x => x.Role).Distinct().ToArray();
            return r.Length > 0 ? r : p.DefaultRole.Length > 0 ? [p.DefaultRole] : [];
        }

        // ---- uçlar

        private sealed record Call(HttpContext C, MetaStore M, Activity Log, ScimProvider P, string Base, CancellationToken Ct)
        {
            public Task Wrote(string action, string target, string detail = "") => Log.Add("scim:" + P.Id, P.Name, Activity.Ip(C), action, target, detail, true);
        }

        public static void Map(WebApplication app)
        {
            Manage(app);
            var g = app.MapGroup("/scim/v2").WithMetadata(new RequestSizeLimitAttribute(4 << 20)).ExcludeFromDescription();
            void On(string method, string path, Func<Call, string, Task<IResult>> run, bool write = false) => g.MapMethods(path, [method], async (HttpContext c, MetaStore m, Activity log, Sso sso, string? id, CancellationToken ct) =>
            {
                var from = "scim|" + Activity.Ip(c);
                if (AccessEndpoints.Locked(from, AccessEndpoints.MaxFromAddress)) return Error(429, "Too many failed attempts.");
                if (!m.Ready) return Error(503, "The server is starting.");
                var auth = c.Request.Headers.Authorization.ToString();
                if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || m.ScimOf(auth[7..].Trim()) is not { } p) { AccessEndpoints.Fail(from); c.Response.Headers.WWWAuthenticate = "Bearer"; return Error(401, "The token is missing or wrong."); }
                var call = new Call(c, m, log, p, sso.PublicUrl(c) + "/scim/v2", ct);
                if (write) await One.WaitAsync(ct);
                try { if (write) await m.Refresh(ct); return await run(call, id ?? ""); }
                catch (ScimException e) { return Error(e.Code, e.Message, e.Type); }
                catch (ArgumentException e) { return Error(e.Message is "email_exists" ? 409 : 400, e.Message, e.Message is "email_exists" ? "uniqueness" : "invalidValue"); }
                catch (JsonException) { return Error(400, "The body is not valid JSON.", "invalidSyntax"); }
                finally { if (write) One.Release(); }
            });

            On("GET", "/ServiceProviderConfig", (x, _) => Task.FromResult(Reply(new { schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:ServiceProviderConfig" }, patch = new { supported = true }, bulk = new { supported = false, maxOperations = 0, maxPayloadSize = 0 }, filter = new { supported = true, maxResults = MostPerPage }, changePassword = new { supported = false }, sort = new { supported = false }, etag = new { supported = false }, authenticationSchemes = new[] { new { type = "oauthbearertoken", name = "Bearer token", description = "The token created in the user settings.", primary = true } } })));
            On("GET", "/ResourceTypes", (x, _) => Task.FromResult(Page([Type(x, "User", UserSchema), Type(x, "Group", GroupSchema)], x.C)));
            On("GET", "/Schemas", (x, _) => Task.FromResult(Page([Schema(UserSchema, "User", ("userName", "string"), ("externalId", "string"), ("displayName", "string"), ("name", "complex"), ("emails", "complex"), ("active", "boolean")), Schema(GroupSchema, "Group", ("displayName", "string"), ("externalId", "string"), ("members", "complex"))], x.C)));

            On("GET", "/Users", async (x, _) =>
            {
                var f = Filter(x.C.Request.Query["filter"]);
                var groups = await Groups(x);
                return Page([.. x.M.Users.Where(u => Owns(x.P, u) && f.All(t => Matches(u, t.Attribute, t.Value))).OrderBy(u => u.Created).ThenBy(u => u.Id, StringComparer.Ordinal).Select(u => (Func<object>)(() => View(x, u, groups)))], x.C);
            });
            On("GET", "/Users/{id}", async (x, id) => Reply(View(x, Mine(x, id), await Groups(x))));
            On("POST", "/Users", async (x, _) =>
            {
                var d = new Draft();
                d.Read(await Body(x));
                var name = AccessEndpoints.UserName(d.UserName);
                var old = x.M.Users.FirstOrDefault(u => Same(u.UserName, name)) ?? (d.Email is { Length: > 0 } mail ? x.M.Users.FirstOrDefault(u => Same(u.Email, mail)) : null);
                // Aynı dizinin girişiyle daha önce gelmiş hesap devralınır; başka hesaplara dizin dokunamaz
                if (old is not null && (old.Id == MetaStore.FirstUser || old.Scim.Length > 0 || x.P.Sso.Length == 0 || !old.Links.Any(l => l.StartsWith(x.P.Sso + "|", StringComparison.Ordinal)))) throw new ScimException(409, "A user with this name or e-mail address already exists.", "uniqueness");
                var groups = await Groups(x);
                var u = Applied(x, old ?? new(Guid.NewGuid().ToString("N")[..12], name, "", "", [], "", true, Storage.Schema.NewSecret()[..16], DateTime.UtcNow, []), d, first: true);
                u = u with { Roles = Roles(x.P, groups, u.Id) };
                await x.M.Save("user", u.Id, u, x.Ct);
                await x.Wrote("user.create", u.UserName, old is null ? "scim" : "scim, linked");
                return Reply(View(x, u, groups), 201, $"{x.Base}/Users/{u.Id}");
            }, write: true);
            On("PUT", "/Users/{id}", async (x, id) => { var d = new Draft(); d.Read(await Body(x)); return await SaveUser(x, Mine(x, id), d); }, write: true);
            On("PATCH", "/Users/{id}", async (x, id) => { var d = new Draft(); Patch(d, await Body(x)); return await SaveUser(x, Mine(x, id), d); }, write: true);
            On("DELETE", "/Users/{id}", async (x, id) =>
            {
                var u = Mine(x, id);
                await x.M.Delete("user", u.Id, x.Ct); // kayıt gidince oturumları da geçersizdir
                foreach (var g in (await Groups(x)).Where(g => g.Members.Contains(u.Id))) await x.M.Put("scimgroup", g.Id, JsonSerializer.Serialize(g with { Members = [.. g.Members.Where(v => v != u.Id)], Updated = DateTime.UtcNow }), x.Ct);
                await x.Wrote("user.delete", u.UserName, "scim");
                return Results.NoContent();
            }, write: true);

            On("GET", "/Groups", async (x, _) =>
            {
                var f = Filter(x.C.Request.Query["filter"]);
                return Page([.. (await Groups(x)).Where(g => f.All(t => Matches(g, t.Attribute, t.Value))).OrderBy(g => g.Created).ThenBy(g => g.Id, StringComparer.Ordinal).Select(g => (Func<object>)(() => View(x, g)))], x.C);
            });
            On("GET", "/Groups/{id}", async (x, id) => Reply(View(x, await Group(x, id))));
            On("POST", "/Groups", async (x, _) =>
            {
                var b = await Body(x);
                var g = Checked(x, new(Guid.NewGuid().ToString("N")[..12], x.P.Id, Str(Field(b, "displayName")), Str(Field(b, "externalId")), [.. Ids(Field(b, "members")).Distinct()], DateTime.UtcNow, DateTime.UtcNow));
                var all = await Groups(x);
                if (all.Any(o => Same(o.Name, g.Name))) throw new ScimException(409, "A group with this name already exists.", "uniqueness");
                if (all.Count >= 2000) throw new ScimException(400, "Too many groups.", "tooMany");
                await SaveGroup(x, all, null, g);
                return Reply(View(x, g), 201, $"{x.Base}/Groups/{g.Id}");
            }, write: true);
            On("PUT", "/Groups/{id}", async (x, id) =>
            {
                var (b, old) = (await Body(x), await Group(x, id));
                var g = Checked(x, old with { Name = Str(Field(b, "displayName")), ExternalId = Field(b, "externalId") is { } e ? Str(e) : old.ExternalId, Members = [.. Ids(Field(b, "members")).Distinct()] });
                await SaveGroup(x, await Groups(x), old, g);
                return Reply(View(x, g));
            }, write: true);
            On("PATCH", "/Groups/{id}", async (x, id) =>
            {
                var (b, old) = (await Body(x), await Group(x, id));
                var g = Checked(x, Patch(old, b));
                await SaveGroup(x, await Groups(x), old, g);
                return Reply(View(x, g));
            }, write: true);
            On("DELETE", "/Groups/{id}", async (x, id) =>
            {
                var g = await Group(x, id);
                await x.M.Put("scimgroup", g.Id, "{}", x.Ct, deleted: true);
                await Regrant(x.M, x.P, (await Groups(x)).Where(o => o.Id != id).ToList(), g.Members, x.Ct);
                await x.Wrote("scim.group-delete", g.Name);
                return Results.NoContent();
            }, write: true);
            foreach (var method in new[] { "GET", "POST", "PUT", "PATCH", "DELETE" }) On(method, "/{**id}", (_, _) => Task.FromResult(Error(404, "There is no such resource.")));
        }

        private static async Task<IResult> SaveUser(Call x, User old, Draft d)
        {
            var u = Applied(x, old, d, first: false);
            // Kapatılan hesabın açık oturumları hemen biter; yeniden açılınca eskileri geri gelmez
            if (old.Active && !u.Active) u = u with { Stamp = Storage.Schema.NewSecret()[..16] };
            if (JsonSerializer.Serialize(u) != JsonSerializer.Serialize(old))
            {
                await x.M.Save("user", u.Id, u, x.Ct);
                await x.Wrote("user.update", u.UserName, old.Active == u.Active ? "scim" : u.Active ? "scim, enabled" : "scim, disabled");
            }

            return Reply(View(x, u, await Groups(x)));
        }

        private static User Applied(Call x, User u, Draft d, bool first)
        {
            var name = d.UserName is null ? u.UserName : AccessEndpoints.UserName(d.UserName);
            if (x.M.Users.Any(v => v.Id != u.Id && Same(v.UserName, name))) throw new ScimException(409, "A user with this name already exists.", "uniqueness");
            var external = d.External is null ? External(u) : AccessEndpoints.Text(d.External, 300);
            return u with { UserName = name, Name = AccessEndpoints.Text(d.Name(u.Name) ?? u.Name, 100), Email = d.Email is null ? first && u.Email.Length == 0 && name.Contains('@') ? AccessEndpoints.Email(x.M, name, u.Id) : u.Email : AccessEndpoints.Email(x.M, d.Email, u.Id), Active = d.Active ?? (first || u.Active), Scim = x.P.Id + "|" + external };
        }

        private static ScimGroup Checked(Call x, ScimGroup g)
        {
            // Bu dizinin olmayan üyeler sayılmaz: başka hesaplara grup üzerinden rol verilemez
            var mine = x.M.Users.Where(u => Owns(x.P, u)).Select(u => u.Id).ToHashSet();
            return g with { Name = AccessEndpoints.Text(g.Name, 300) is { Length: > 0 } n ? n : throw new ScimException(400, "displayName is required.", "invalidValue"), ExternalId = AccessEndpoints.Text(g.ExternalId, 300), Members = [.. g.Members.Where(mine.Contains)], Updated = DateTime.UtcNow };
        }

        private static async Task SaveGroup(Call x, List<ScimGroup> all, ScimGroup? old, ScimGroup g)
        {
            if (old is not null && !Same(old.Name, g.Name) && all.Any(o => o.Id != g.Id && Same(o.Name, g.Name))) throw new ScimException(409, "A group with this name already exists.", "uniqueness");
            await x.M.Put("scimgroup", g.Id, JsonSerializer.Serialize(g), x.Ct);
            await Regrant(x.M, x.P, [.. all.Where(o => o.Id != g.Id), g], (old?.Members ?? []).Union(g.Members), x.Ct);
            await x.Wrote(old is null ? "scim.group-create" : "scim.group-update", g.Name, $"{g.Members.Length} members");
        }

        private static async Task Regrant(MetaStore m, ScimProvider p, List<ScimGroup> groups, IEnumerable<string> users, CancellationToken ct)
        {
            var changed = false;
            foreach (var u in m.Users.Where(u => Owns(p, u)).IntersectBy(users, u => u.Id).ToList())
            {
                var roles = Roles(p, groups, u.Id);
                if (roles.ToHashSet().SetEquals(u.Roles)) continue;
                await m.Put("user", u.Id, JsonSerializer.Serialize(u with { Roles = roles }), ct);
                changed = true;
            }

            if (changed) await m.Refresh(ct);
        }

        private static async Task<JsonObject> Body(Call x) => await JsonNode.ParseAsync(x.C.Request.Body, documentOptions: new() { MaxDepth = 16 }, cancellationToken: x.Ct) as JsonObject ?? throw new ScimException(400, "A JSON object was expected.", "invalidSyntax");
        private static async Task<List<ScimGroup>> Groups(Call x) => [.. (await x.M.List("scimgroup", x.Ct)).Select(v => v.Value.Deserialize<ScimGroup>()!).Where(g => g.Provider == x.P.Id)];
        private static async Task<ScimGroup> Group(Call x, string id) => (await x.M.Get("scimgroup", id, x.Ct))?.Deserialize<ScimGroup>() is { } g && g.Provider == x.P.Id ? g : throw new ScimException(404, "There is no such group.");
        private static User Mine(Call x, string id) => x.M.Users.FirstOrDefault(u => u.Id == id && Owns(x.P, u)) ?? throw new ScimException(404, "There is no such user.");

        private static object View(Call x, User u, List<ScimGroup> groups)
        {
            var (given, family) = Split(u.Name);
            return new { schemas = new[] { UserSchema }, id = u.Id, externalId = External(u) is { Length: > 0 } e ? e : null, userName = u.UserName, displayName = u.Name, name = new { formatted = u.Name, givenName = given, familyName = family }, emails = u.Email.Length > 0 ? new[] { new { value = u.Email, type = "work", primary = true } } : [], active = u.Active, groups = groups.Where(g => g.Members.Contains(u.Id)).Select(g => new { value = g.Id, display = g.Name }), meta = new { resourceType = "User", created = u.Created, location = $"{x.Base}/Users/{u.Id}" } };
        }

        private static object View(Call x, ScimGroup g)
        {
            var bare = x.C.Request.Query["excludedAttributes"].ToString().Contains("members", StringComparison.OrdinalIgnoreCase);
            return new { schemas = new[] { GroupSchema }, id = g.Id, externalId = g.ExternalId.Length > 0 ? g.ExternalId : null, displayName = g.Name, members = bare ? null : g.Members.Select(m => new { value = m, display = x.M.Users.FirstOrDefault(u => u.Id == m)?.UserName }), meta = new { resourceType = "Group", created = g.Created, lastModified = g.Updated, location = $"{x.Base}/Groups/{g.Id}" } };
        }

        private static Func<object> Type(Call x, string name, string schema) => () => new { schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:ResourceType" }, id = name, name, endpoint = $"/{name}s", schema, meta = new { resourceType = "ResourceType", location = $"{x.Base}/ResourceTypes/{name}" } };
        private static Func<object> Schema(string id, string name, params (string Name, string Type)[] fields) => () => new { schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:Schema" }, id, name, attributes = fields.Select(f => new { name = f.Name, type = f.Type, multiValued = f.Name is "emails" or "members", required = f.Name == "userName" || name == "Group" && f.Name == "displayName", caseExact = false, mutability = "readWrite", returned = "default", uniqueness = f.Name == "userName" ? "server" : "none" }) };

        internal static (int Start, int Count) Range(string? start, string? count) => (int.TryParse(start, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var s) ? Math.Max(s, 1) : 1, int.TryParse(count, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 0, MostPerPage) : 100);
        private static IResult Page(List<Func<object>> all, HttpContext c)
        {
            var (start, count) = Range(c.Request.Query["startIndex"], c.Request.Query["count"]);
            var page = all.Skip(start - 1).Take(count).Select(f => f()).ToList();
            return Reply(new { schemas = new[] { Message + "ListResponse" }, totalResults = all.Count, startIndex = start, itemsPerPage = page.Count, Resources = page });
        }

        private static readonly JsonSerializerOptions Out = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, Encoder = Json.Relaxed.Encoder };
        private sealed class Located(IResult inner, string at) : IResult { public Task ExecuteAsync(HttpContext c) { c.Response.Headers.Location = at; return inner.ExecuteAsync(c); } }
        private static IResult Reply(object body, int code = 200, string? at = null) { var r = Results.Text(JsonSerializer.Serialize(body, ListNames), Mime, statusCode: code); return at is null ? r : new Located(r, at); }
        // "Resources" büyük harfle başlar; Web adlandırması küçültmesin
        private static readonly JsonSerializerOptions ListNames = new(Out) { PropertyNamingPolicy = null };
        private static IResult Error(int code, string detail, string type = "") => Results.Text(JsonSerializer.Serialize(new { schemas = new[] { Message + "Error" }, status = code.ToString(CultureInfo.InvariantCulture), scimType = type.Length > 0 ? type : null, detail }, Out), Mime, statusCode: code);

        // ---- arayüz: dizin bağlantıları. Rol dağıttığı için kullanıcı yönetme yetkisi ister.

        public sealed record ProviderRequest(string? Name, bool Enabled, string? DefaultRole, GroupRole[]? Map, string? Sso);

        private static void Manage(WebApplication app)
        {
            var api = app.MapGroup("/api/scim").Need(Perm.Users);
            api.MapGet("", async (HttpContext c, MetaStore m, Sso sso, CancellationToken ct) =>
            {
                var groups = (await m.List("scimgroup", ct)).Select(v => v.Value.Deserialize<ScimGroup>()!).ToList();
                return Results.Json(new { url = sso.PublicUrl(c) + "/scim/v2", providers = m.Scim.Select(p => new { p.Id, p.Name, p.Enabled, p.Hint, p.Created, p.DefaultRole, p.Map, p.Sso, users = m.Users.Count(u => Owns(p, u)), active = m.Users.Count(u => Owns(p, u) && u.Active), groups = groups.Where(g => g.Provider == p.Id).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).Select(g => new { g.Name, members = g.Members.Length }) }) });
            });
            api.MapPost("", async (HttpContext c, MetaStore m, Activity log, ProviderRequest r, CancellationToken ct) =>
            {
                if (m.Scim.Count >= 20) throw new ArgumentException("scim_too_many");
                var (secret, hash, hint) = MetaStore.NewScimToken();
                var p = Build(c, m, new(Guid.NewGuid().ToString("N")[..12], "", true, hash, hint, DateTime.UtcNow, "", []), r);
                await m.Save("scim", p.Id, p, ct);
                await log.Add(c, "scim.create", p.Name);
                return Results.Json(new { p.Id, secret }, statusCode: 201);
            });
            api.MapPut("/{id}", (HttpContext c, MetaStore m, Activity log, string id, ProviderRequest r, CancellationToken ct) => Alone(async () =>
            {
                await m.Refresh(ct);
                Grant(c, m, Find(m, id)); // daha yetkili hesapları yöneten bağlantı da değiştirilemez
                var p = Build(c, m, Find(m, id), r);
                await m.Save("scim", id, p, ct);
                var groups = (await m.List("scimgroup", ct)).Select(v => v.Value.Deserialize<ScimGroup>()!).ToList();
                await Regrant(m, p, groups, m.Users.Where(u => Owns(p, u)).Select(u => u.Id).ToList(), ct);
                await log.Add(c, "scim.update", p.Name, p.Enabled ? "" : "disabled");
                return Results.NoContent();
            }, ct));
            api.MapPost("/{id}/token", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
            {
                var p = Find(m, id);
                Grant(c, m, p);
                var (secret, hash, hint) = MetaStore.NewScimToken();
                await m.Save("scim", id, p with { Hash = hash, Hint = hint }, ct);
                await log.Add(c, "scim.token", p.Name);
                return Results.Json(new { secret });
            });
            // Bağlantı kalkınca hesaplar silinmez; bundan sonra elle yönetilir
            api.MapDelete("/{id}", (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => Alone(async () =>
            {
                var p = Find(m, id);
                Grant(c, m, p);
                await m.Delete("scim", id, ct);
                foreach (var u in m.Users.Where(u => Owns(p, u)).ToList()) await m.Put("user", u.Id, JsonSerializer.Serialize(u with { Scim = "" }), ct);
                foreach (var (key, v) in await m.List("scimgroup", ct)) if (v.Deserialize<ScimGroup>()!.Provider == id) await m.Put("scimgroup", key, "{}", ct, deleted: true);
                await m.Refresh(ct);
                await log.Add(c, "scim.delete", p.Name);
                return Results.NoContent();
            }, ct));
        }

        private static async Task<IResult> Alone(Func<Task<IResult>> f, CancellationToken ct) { await One.WaitAsync(ct); try { return await f(); } finally { One.Release(); } }
        private static ScimProvider Find(MetaStore m, string id) => m.Scim.FirstOrDefault(p => p.Id == id) ?? throw new KeyNotFoundException();
        /// <summary>Kimse kendi yetkisinden fazlasını dizin üzerinden dağıtamaz.</summary>
        private static void Grant(HttpContext c, MetaStore m, ScimProvider p) { foreach (var id in p.Map.Select(x => x.Role).Append(p.DefaultRole).Where(x => x.Length > 0).Distinct()) AccessEndpoints.RoleIds(c, m, [id]); }
        private static ScimProvider Build(HttpContext c, MetaStore m, ScimProvider old, ProviderRequest r)
        {
            var sso = r.Sso ?? "";
            if (sso.Length > 0)
            {
                var s = m.Sso.FirstOrDefault(x => x.Id == sso) ?? throw new ArgumentException("scim_sso");
                // Herkesin hesap açabildiği girişte kullanıcı adı kimliği kanıtlamaz
                if (s.Authority == "https://accounts.google.com" || new[] { "/common", "/organizations", "/consumers" }.Any(s.Authority.Contains)) throw new ArgumentException("scim_sso_open");
            }

            var p = old with { Name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 60), "name_required"), Enabled = r.Enabled, DefaultRole = r.DefaultRole ?? "", Map = [.. (r.Map ?? []).Select(x => new GroupRole(AccessEndpoints.Text(x.Group, 300), x.Role)).Where(x => x.Group.Length > 0).Take(200)], Sso = sso };
            Grant(c, m, p);
            return p;
        }
    }
}

namespace LogServer.Storage
{
    using LogServer.Access;

    public sealed partial class MetaStore
    {
        internal static (string Secret, string Hash, string Hint) NewScimToken()
        {
            var secret = $"{Settings.Brand.ToLowerInvariant()[..2]}_sc_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            return (secret, Hash(secret), secret[..9] + "…" + secret[^4..]);
        }

        /// <summary>Anahtarın sahibi. Bütün bağlantılara bakılır; süreden hangisinin tuttuğu anlaşılmaz.</summary>
        public ScimProvider? ScimOf(string secret)
        {
            if (secret.Length is 0 or > 200) return null;
            var h = Encoding.ASCII.GetBytes(Hash(secret));
            ScimProvider? found = null;
            foreach (var p in Scim) if (CryptographicOperations.FixedTimeEquals(h, Encoding.ASCII.GetBytes(p.Hash)) && p.Enabled) found = p;
            return found;
        }

        /// <summary>
        /// Dizinin gönderdiği hesap, aynı dizinin girişinden gelen kişiyle eşleşiyorsa. Bu girişte başka bir kimliğe bağlanmış hesap ada bakılarak verilmez.
        /// Doğrulanmamış e-posta kullanıcı adı yerine de geçmez: adı olmayan kimlikte ad, e-postanın kendisidir.
        /// </summary>
        internal User? ScimUser(string sso, External x) => Scim.Where(p => p.Enabled && p.Sso == sso).Select(p => Users.FirstOrDefault(u => u.Id != FirstUser && u.Scim == p.Id + "|" + x.Subject) ?? Users.FirstOrDefault(u => u.Id != FirstUser && u.Scim.StartsWith(p.Id + "|", StringComparison.Ordinal) && !u.Links.Any(l => l.StartsWith(sso + "|", StringComparison.Ordinal)) && ((x.EmailVerified != false || !x.UserName.Contains('@')) && u.UserName.Equals(x.UserName, StringComparison.OrdinalIgnoreCase) || x is { EmailVerified: true, Email.Length: > 0 } && u.Email.Equals(x.Email, StringComparison.OrdinalIgnoreCase)))).FirstOrDefault(u => u is not null);
        /// <summary>Rolleri dizin veriyorsa giriş sırasında gelen gruplar onları değiştirmez.</summary>
        internal bool ScimManaged(User u) => u.Scim.Length > 0 && Scim.Any(p => u.Scim.StartsWith(p.Id + "|", StringComparison.Ordinal));
        internal bool RoleUsed(string id) => Users.Any(u => u.Roles.Contains(id)) || Sso.Any(p => p.DefaultRole == id || p.Map.Any(x => x.Role == id)) || Scim.Any(p => p.DefaultRole == id || p.Map.Any(x => x.Role == id)) || Security.Roles?.Contains(id) == true;
    }
}
