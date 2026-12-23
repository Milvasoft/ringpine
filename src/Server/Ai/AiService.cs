using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;
using Activity = LogServer.Access.Activity;

namespace LogServer.Ai;

/// <param name="Provider">anthropic ya da compatible (OpenAI'ın sohbet arayüzü)</param>
/// <param name="Url">Yalnızca compatible için: sunucunun kök adresi.</param>
/// <param name="UserLimit">Kişi başına günlük istek; 0: sınır yok.</param>
/// <param name="Auto">Yeni hata uyarısına kısa açıklama ekle.</param>
public sealed record AiConfig(string Provider, string Url, string Key, string Model, int UserLimit = 50, int TotalLimit = 500, bool Auto = false, int AutoLimit = 20)
{
    public bool Compatible => Provider == "compatible";
    public bool Ready => Compatible ? Url.Length > 0 && Model.Length > 0 : Key.Length > 0;
    /// <summary>Verinin gittiği yer; arayüz bunu açıkça yazar.</summary>
    public string Host => Compatible ? Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : "" : "api.anthropic.com";
    public IChatModel Create() => Compatible ? new CompatibleModel(Url, Key, Model) : new AnthropicModel(Key, Model);
}

/// <summary>AI ayarı, günlük sınırlar ve kullanım sayımı. Sınırlar veritabanından sayılır; sunucu birden fazlaysa da tutar.</summary>
public sealed class AiService(MetaStore meta, ClickHouse ch, Settings settings, Protector protector, ILogger<AiService> log)
{
    public sealed record SettingsRequest(string? Key, string? Model, string? Provider = null, string? Url = null, int? UserLimit = null, int? TotalLimit = null, bool? Auto = null, int? AutoLimit = null);
    private const int AtOnce = 8, AtOncePerUser = 2;
    private readonly MetaStore _meta = meta;
    private readonly ClickHouse _ch = ch;
    private readonly Settings _s = settings;
    private readonly Protector _protector = protector;
    private readonly ILogger<AiService> _log = log;
    private readonly ConcurrentDictionary<string, int> _running = new();
    private readonly SemaphoreSlim _count = new(1, 1);

    private bool FromEnvironment => _s.AiKey.Length > 0 || _s.AiUrl.Length > 0;

    public async Task<AiConfig> Config(CancellationToken ct)
    {
        var v = (await _meta.List("setting", ct)).FirstOrDefault(x => x.Key == "ai").Value;
        string S(string n) => v.ValueKind == JsonValueKind.Object ? LogQueries.Str(v, n) : "";
        int N(string n, int or) => int.TryParse(S(n), out var x) ? x : or;
        // Ortamdaki anahtar yalnızca ortamda yazan yere gider; arayüzden yazılan bir adrese gönderilmez
        var provider = _s.AiUrl.Length > 0 ? "compatible" : S("provider") == "compatible" ? "compatible" : "anthropic";
        var stored = _s.AiUrl.Length > 0 || (_s.AiKey.Length > 0 && provider == "anthropic") ? _s.AiKey : _protector.Reveal(S("key"));
        var model = S("model") is { Length: > 0 } m ? m : _s.AiModel.Length > 0 ? _s.AiModel : provider == "anthropic" ? Explain.DefaultModel : "";
        return new(provider, _s.AiUrl.Length > 0 ? _s.AiUrl.TrimEnd('/') : S("url"), stored, model, N("userLimit", 50), N("totalLimit", 500), S("auto") == "true", N("autoLimit", 20));
    }

    /// <summary>Formdan gelen ayar. Sağlayıcı ya da adres değiştiyse kayıtlı anahtar yeni yere kendiliğinden gitmez.</summary>
    public static AiConfig Merge(AiConfig old, SettingsRequest r, bool fixedPlace)
    {
        var provider = fixedPlace ? old.Provider : r.Provider switch { null => old.Provider, "anthropic" or "compatible" => r.Provider, _ => throw new ArgumentException("ai_provider_unknown") };
        var url = provider == "anthropic" ? "" : fixedPlace || r.Url is null ? old.Url : Outbound.Url(r.Url, "ai");
        if (provider == "compatible" && url.Length == 0) throw new ArgumentException("ai_url_invalid");
        var moved = provider != old.Provider || !url.Equals(old.Url, StringComparison.Ordinal);
        if (moved && r.Key is null && old.Key.Length > 0) throw new ArgumentException("ai_key_again");
        var key = r.Key is null ? old.Key : r.Key.Trim();
        if (key.Length > 1000 || key.Any(char.IsControl)) throw new ArgumentException("key is too long");
        var model = r.Model?.Trim() ?? "";
        if (model.Length > 200) throw new ArgumentException("ai_model_required");
        if (model.Length == 0) model = provider == "anthropic" ? Explain.DefaultModel : throw new ArgumentException("ai_model_required");
        static int Limit(int? v, int or) => v is null ? or : v is >= 0 and <= 1_000_000 ? v.Value : throw new ArgumentException("ai_limit_invalid");
        return new(provider, url, key, model, Limit(r.UserLimit, old.UserLimit), Limit(r.TotalLimit, old.TotalLimit), r.Auto ?? old.Auto, Limit(r.AutoLimit, old.AutoLimit));
    }

    /// <summary>Günlük sınıra bakar ve isteği baştan sayar; aynı anda gelen istekler sınırı böyle aşamaz.</summary>
    public async Task<AiRun> Begin(AiConfig cfg, string kind, string user, string name, CancellationToken ct)
    {
        if (!cfg.Ready) throw new ArgumentException("ai_key_missing");
        if (_running.AddOrUpdate(user, 1, (_, n) => n + 1) > AtOncePerUser || _running.Values.Sum() > AtOnce) { Leave(user); throw new ArgumentException("ai_too_many"); }
        var held = false;
        try
        {
            // Sayma ile yazma arasına başka istek girmesin; girerse ikisi de sınırın altında görünür
            await _count.WaitAsync(ct);
            held = true;
            if (kind != "test")
            {
                var (mine, all) = await Used(user, kind == "auto", ct);
                if (kind == "auto") { if (all >= cfg.AutoLimit) throw new ArgumentException("ai_limit_total"); }
                else if (cfg.UserLimit > 0 && mine >= cfg.UserLimit) throw new ArgumentException("ai_limit_user");
                else if (cfg.TotalLimit > 0 && all >= cfg.TotalLimit) throw new ArgumentException("ai_limit_total");
            }

            var run = new AiRun(this, cfg, kind, user, name);
            await Write(run, 1, ct);
            return run;
        }
        catch { Leave(user); throw; }
        finally { if (held) _count.Release(); }
    }

    private void Leave(string user) { if (_running.AddOrUpdate(user, 0, (_, n) => n - 1) <= 0) _running.TryRemove(new(user, 0)); }

    internal async Task End(AiRun r)
    {
        Leave(r.User);
        try { if (r.Calls > 0) await Write(r, 0, CancellationToken.None); }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException) { _log.LogWarning("AI usage was not recorded: {Error}", e.Message.Split('\n')[0]); }
    }

    private Task Write(AiRun r, int requests, CancellationToken ct)
    {
        var row = JsonSerializer.Serialize(new { id = Guid.NewGuid().ToString("N"), user = r.User, user_name = r.Name, kind = r.Kind, model = r.Config.Model, requests, calls = r.Calls, input = r.Input, output = r.Output }, Json.Relaxed);
        return _ch.Execute($"INSERT INTO {_ch.Db}.ai_calls (id, user, user_name, kind, model, requests, calls, input, output) FORMAT JSONEachRow\n{row}", ct);
    }

    /// <summary>Bugünkü (UTC) istekler: kişinin ve herkesin. Uyarı açıklamaları ayrı sayılır.</summary>
    public async Task<(long Mine, long All)> Used(string user, bool auto, CancellationToken ct)
    {
        var r = (await _ch.Query($"SELECT sumIf(requests, user = {{u:String}}) AS mine, sum(requests) AS n FROM {_ch.Db}.ai_calls WHERE ts >= toStartOfDay(now('UTC')) AND kind {(auto ? "= 'auto'" : "NOT IN ('auto', 'test')")}", new Dictionary<string, object> { ["u"] = user }, ct))[0];
        return ((long)LogQueries.Num(r, "mine"), (long)LogQueries.Num(r, "n"));
    }

    public void Failed(AiException e) { if (e.Detail.Length > 0) _log.LogWarning("AI request failed ({Code}): {Error}", e.Code, e.Detail.Split('\n')[0]); }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/ai/settings", async (HttpContext c, AiService ai, CancellationToken ct) =>
        {
            var a = await ai.Config(ct);
            var admin = c.Actor().Can(Perm.Settings);
            var (mine, all) = await ai.Used(c.Actor().Id, false, ct);
            return Results.Json(new
            {
                hasKey = a.Key.Length > 0, ready = a.Ready, fromEnvironment = a.Compatible ? ai._s.AiUrl.Length > 0 : ai._s.AiKey.Length > 0, model = a.Model, hint = a.Key.Length > 8 ? "…" + a.Key[^4..] : "",
                provider = a.Provider, host = a.Host, url = admin ? a.Url : null, a.UserLimit, a.TotalLimit, a.Auto, a.AutoLimit, usedToday = mine, allToday = all,
            });
        }).Need(Perm.Ai);
        app.MapPut("/api/ai/settings", async (HttpContext c, AiService ai, Activity act, SettingsRequest r, CancellationToken ct) =>
        {
            var old = await ai.Config(ct);
            var env = ai._s.AiUrl.Length > 0;
            // Ortamdaki anahtar veritabanına kopyalanmaz
            var secret = env || (ai._s.AiKey.Length > 0 && !old.Compatible);
            var next = Merge(secret ? old with { Key = "" } : old, r, env);
            var key = env || (ai._s.AiKey.Length > 0 && !next.Compatible) ? "" : next.Key;
            await ai._meta.Put("setting", "ai", JsonSerializer.Serialize(new { key = ai._protector.Protect(key), model = next.Model, provider = next.Provider, url = env ? "" : next.Url, userLimit = next.UserLimit, totalLimit = next.TotalLimit, auto = next.Auto, autoLimit = next.AutoLimit }, Json.Relaxed), ct);
            await act.Add(c, "settings.ai", next.Model, string.Join(", ", new[] { next.Host, r.Key is null ? "" : key.Length > 0 ? "key" : "key removed" }.Where(x => x.Length > 0)));
            return Results.NoContent();
        }).Need(Perm.Settings);
        app.MapPost("/api/ai/test", async (HttpContext c, AiService ai, SettingsRequest r, CancellationToken stop) =>
        {
            var old = await ai.Config(stop);
            var cfg = Merge(old, r, ai._s.AiUrl.Length > 0);
            // Yerel model ilk istekte belleğe yüklenir
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(TimeSpan.FromSeconds(90));
            var clock = Stopwatch.StartNew();
            await using var run = await ai.Begin(cfg, "test", c.Actor().Id, c.Actor().Name, stop);
            var tool = new ToolSpec("ping", "Answers with pong. Used to check that tools work.", JsonSerializer.SerializeToElement(new { type = "object", properties = new { word = new { type = "string", description = "Any word" } }, required = new[] { "word" } }));
            try
            {
                var a = await run.Ask(new("This is a connection test. Call the tool ping once with the word hello.", [new(true, "Call ping now.")], [tool], 2000, Quick: true), null, limit.Token);
                return Results.Json(new { ok = true, tools = a.Calls.Any(x => x.Name == "ping"), ms = clock.ElapsedMilliseconds });
            }
            // Araç bilmeyen model açıklama ve arama çevirisi için yine kullanılabilir
            catch (AiException e) when (e.Code == "ai_no_tools") { return Results.Json(new { ok = true, tools = false, ms = clock.ElapsedMilliseconds }); }
            catch (AiException e) { ai.Failed(e); return Results.Json(new { ok = false, error = e.Code, ms = clock.ElapsedMilliseconds }); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return Results.Json(new { ok = false, error = "ai_slow", ms = clock.ElapsedMilliseconds }); }
        }).Need(Perm.Settings);
        app.MapGet("/api/ai/usage", async (AiService ai, int? days, CancellationToken ct) =>
        {
            var d = Math.Clamp(days ?? 30, 1, 365);
            var from = $"ts >= toStartOfDay(now('UTC')) - INTERVAL {d - 1} DAY";
            var byDay = ai._ch.Query($"SELECT toString(toDate(ts, 'UTC')) AS day, sum(requests) AS r, sum(calls) AS c, sum(input) AS i, sum(output) AS o FROM {ai._ch.Db}.ai_calls WHERE {from} GROUP BY day ORDER BY day", null, ct);
            var byUser = ai._ch.Query($"SELECT user, argMax(user_name, ts) AS name, sum(requests) AS r, sum(calls) AS c, sum(input) AS i, sum(output) AS o FROM {ai._ch.Db}.ai_calls WHERE {from} GROUP BY user ORDER BY i + o DESC LIMIT 20", null, ct);
            var byKind = ai._ch.Query($"SELECT kind, sum(requests) AS r, sum(calls) AS c, sum(input) AS i, sum(output) AS o FROM {ai._ch.Db}.ai_calls WHERE {from} GROUP BY kind ORDER BY i + o DESC", null, ct);
            static object Row(JsonElement x) => new { requests = LogQueries.Num(x, "r"), calls = LogQueries.Num(x, "c"), input = LogQueries.Num(x, "i"), output = LogQueries.Num(x, "o") };
            return Results.Json(new
            {
                days = d,
                byDay = (await byDay).Select(x => new { day = LogQueries.Str(x, "day"), n = Row(x) }),
                byUser = (await byUser).Select(x => new { id = LogQueries.Str(x, "user"), name = LogQueries.Str(x, "name"), n = Row(x) }),
                byKind = (await byKind).Select(x => new { kind = LogQueries.Str(x, "kind"), n = Row(x) }),
            });
        }).Need(Perm.Settings);
    }
}

/// <summary>Tek bir istek: içindeki model çağrılarını ve tokenları toplar, bitince yazar.</summary>
public sealed class AiRun(AiService owner, AiConfig config, string kind, string user, string name) : IAsyncDisposable
{
    private readonly AiService _owner = owner;
    private readonly IChatModel _model = config.Create();
    public AiConfig Config { get; } = config;
    public string Kind { get; } = kind;
    public string User { get; } = user;
    public string Name { get; } = name;
    public int Calls { get; private set; }
    public long Input { get; private set; }
    public long Output { get; private set; }

    public async Task<Reply> Ask(ModelRequest r, Func<string, Task>? text, CancellationToken ct)
    {
        Calls++;
        var a = await _model.Ask(r, text, ct);
        Input += a.Input;
        Output += a.Output;
        return a;
    }

    public async ValueTask DisposeAsync() => await _owner.End(this);
}

/// <summary>Tarayıcıya olay akışı. Uzun sessizlikte boş satır gönderir ki aradaki vekil sunucu bağlantıyı kesmesin.</summary>
public sealed class Sse : IAsyncDisposable
{
    private readonly HttpContext _c;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stop;
    private readonly Task _ping;

    public Sse(HttpContext c)
    {
        _c = c;
        c.Response.ContentType = "text/event-stream";
        c.Response.Headers.CacheControl = "no-cache";
        c.Response.Headers["X-Accel-Buffering"] = "no";
        c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted);
        _ping = Ping();
    }

    public Task Send(object o) => Write($"data: {JsonSerializer.Serialize(o, Json.Relaxed)}\n\n", _c.RequestAborted);

    private async Task Write(string s, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try { await _c.Response.WriteAsync(s, ct); await _c.Response.Body.FlushAsync(ct); }
        finally { _one.Release(); }
    }

    private async Task Ping()
    {
        try { while (true) { await Task.Delay(TimeSpan.FromSeconds(15), _stop.Token); await Write(": \n\n", _stop.Token); } }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync() { await _stop.CancelAsync(); await _ping; _stop.Dispose(); }
}
