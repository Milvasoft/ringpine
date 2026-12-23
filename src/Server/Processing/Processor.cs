using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;

namespace LogServer.Processing;

/// <summary>
/// Kuralların hazır halini ve sayılarını tutar. Giriş yolu yalnızca belleğe bakar; kural yokken tek bir alan okunur.
/// Sayılar ve satırlardan çıkan metrikler on saniyede bir veritabanına yazılır.
/// </summary>
public sealed class Processor(MetaStore meta, Settings settings, ClickHouse ch, Bootstrap boot, ILogger<Processor> log) : BackgroundService
{
    private sealed record Set(IReadOnlyList<ProcessingRule> Of, Compiled[] Rules);
    public sealed class Count { public long Matched, Dropped, Failed; }
    private readonly record struct Series(string Name, string Project, string Service, string Env, DateTime Minute, string Labels);
    internal sealed class Batch(string text, string token)
    {
        public string Text { get; } = text;
        public string Token { get; } = token;
        private int _shard = -1;
        private bool _maybe;

        /// <summary>Yazılmış olabilecek parti hep aynı parçaya gider: yinelenen partiyi yalnızca ilk gittiği parça tanır.</summary>
        public int Shard(Func<string, int> pick) => _maybe ? _shard : _shard = pick(Token);
        public void Failed(Exception e) => _maybe |= !ClickHouse.NeverSent(e);
    }


    /// <summary>İki yazma arasında tutulan en çok seri; aşan satırlar etiketsiz tek seride toplanır, sayı kaybolmaz.</summary>
    internal const int MaxSeries = 20_000;
    private const string Other = "(other)";

    private readonly MetaStore _meta = meta;
    private readonly Settings _s = settings;
    private readonly ClickHouse _ch = ch;
    private readonly Bootstrap _boot = boot;
    private readonly ILogger<Processor> _log = log;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, Count> _counts = new();
    private ConcurrentDictionary<Series, long> _series = new();
    private volatile Set _set = new([], []);
    private Batch? _countBatch, _metricBatch;

    /// <summary>Bir isteğin satırlarına uygulanacak kurallar; kural yoksa null.</summary>
    public Run? Begin()
    {
        var now = _meta.Processing;
        if (now.Count == 0) return null;
        var set = ReferenceEquals(now, _set.Of) ? _set : Prepare(now);
        return set.Rules.Length == 0 ? null : new(this, set.Rules);
    }

    /// <summary>Ayarlar her değiştiğinde liste yenilenir; içeriği aynı kalan kural yeniden hazırlanmaz.</summary>
    private Set Prepare(IReadOnlyList<ProcessingRule> now)
    {
        lock (_gate)
        {
            if (ReferenceEquals(now, _set.Of)) return _set;
            static string Text(ProcessingRule r) => JsonSerializer.Serialize(r with { Order = 0, Name = "" });
            var old = _set.Rules.ToDictionary(c => Text(c.Rule));
            var rules = new List<Compiled>();
            foreach (var r in now.Where(r => r.Enabled).OrderBy(r => r.Order))
                try { rules.Add(old.GetValueOrDefault(Text(r)) ?? new(r)); }
                catch (Exception e) when (e is ArgumentException or QuerySyntaxException) { _log.LogWarning("Processing rule {Name} is skipped: {Error}", r.Name, e.Message); }
            return _set = new(now, [.. rules]);
        }
    }

    /// <summary>Tek isteğin işlenişi. Sayılar satırlar kuyruğa yazıldıktan sonra eklenir: yinelenen ya da reddedilen parti iki kez sayılmaz.</summary>
    public sealed class Run(Processor owner, Compiled[] rules)
    {
        private readonly Processor _owner = owner;
        private readonly Compiled[] _rules = rules;
        private readonly Count[] _n = [.. rules.Select(_ => new Count())];
        private Dictionary<Series, long>? _series;

        /// <summary>Kuralları sırayla uygular; satır atılacaksa yanlış döner.</summary>
        /// <param name="service">Anahtarın bağlı olduğu servis: hiçbir kural, sonraki kuralın ya da metriğin gördüğü servisi de değiştiremez.</param>
        public bool Apply(LogEvent e, Masker masker, string service = "")
        {
            for (var i = 0; i < _rules.Length; i++)
            {
                var o = _rules[i].Apply(e, masker, _owner._s.MaxAttributes, Add);
                if (service.Length > 0) e.Service = service;
                switch (o)
                {
                    case Outcome.Matched: _n[i].Matched++; break;
                    case Outcome.Failed: _n[i].Failed++; break;
                    case Outcome.Dropped: _n[i].Matched++; _n[i].Dropped++; return false;
                }
            }

            return true;
        }

        /// <summary>İz adımlarına yalnızca gizleme kuralları uygulanır.</summary>
        public void Apply(Span s, Masker masker)
        {
            for (var i = 0; i < _rules.Length; i++)
            {
                if (_rules[i].Rule.Kind != "mask") continue;
                // Koşul, adımın kendisi gizlenmeden önceki haline sorulur
                var events = s.Events.Length > 0 && _rules[i].Wants(s.E) ? _rules[i].MaskEvents(s.Events, masker) : s.Events;
                var o = _rules[i].Apply(s.E, masker, _owner._s.MaxAttributes);
                if (o == Outcome.Failed) _n[i].Failed++;
                else if (o == Outcome.Matched || !ReferenceEquals(events, s.Events)) _n[i].Matched++;
                s.Events = events;
            }
        }

        private void Add(ProcessingRule r, LogEvent e)
        {
            var labels = r.Fields is not { Length: > 0 } f ? "{}" : JsonSerializer.Serialize(f.ToDictionary(n => n, n => Lines.Get(e, n) is { } v ? Label(n, v) : ""), Json.Relaxed);
            var t = e.Timestamp;
            var key = new Series(r.To, e.Project, e.Service, e.Env, new(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc), labels);
            _series ??= [];
            _series[key] = _series.GetValueOrDefault(key) + 1;
        }

        // Etiket de log gibi gizlenir: metrik, maskelenmemiş değerin çıkış yolu olmasın
        private string Label(string name, string value)
        {
            var v = Masker.IsSecretKey(name) ? _owner.Masks.Custom("secret", value) : _owner.Masks.Text(value);
            return v.Length > 200 ? v[..200] : v;
        }

        public void Commit()
        {
            for (var i = 0; i < _rules.Length; i++)
            {
                var n = _n[i];
                if (n is { Matched: 0, Failed: 0 }) continue;
                var c = _owner._counts.GetOrAdd(_rules[i].Rule.Id, _ => new());
                Interlocked.Add(ref c.Matched, n.Matched); Interlocked.Add(ref c.Dropped, n.Dropped); Interlocked.Add(ref c.Failed, n.Failed);
            }

            if (_series is null) return;
            var minute = DateTime.UtcNow;
            minute = new(minute.Ticks - minute.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
            // Okuma kilidi: yazan iş parçacığı sözlüğü değiştirirken araya giren sayı kaybolmasın
            _owner._swap.EnterReadLock();
            try
            {
                var all = _owner._series;
                foreach (var (k, n) in _series)
                {
                    var key = all.Count < MaxSeries || all.ContainsKey(k) ? k : new Series(k.Name, k.Project, Other, "", minute, "{}");
                    all.AddOrUpdate(key, n, (_, x) => x + n);
                }
            }
            finally { _owner._swap.ExitReadLock(); }
        }
    }

    private readonly ReaderWriterLockSlim _swap = new();
    private Masker? _masks;
    private Masker Masks => _masks ??= new(_meta.MaskKeyBytes, _s.MaskPersonal);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _boot.SchemaReady.WaitAsync(stop);
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stop);
                if (_boot.Works) await Save(stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken ct) { await base.StopAsync(ct); await Save(ct); }

    /// <summary>Yarıda kalan parti aynı kimlikle yeniden gönderilir; veritabanı ikinci kez gelen partiyi yok sayar.</summary>
    private async Task Save(CancellationToken ct)
    {
        try
        {
            _countBatch ??= Counts();
            if (_countBatch is { } a) { await _ch.Execute($"INSERT INTO {_ch.Db}.processing (day, rule, matched, dropped, failed) FORMAT JSONEachRow\n{a.Text}", ct, Once(a)); _countBatch = null; }
            _metricBatch ??= Points();
            if (_metricBatch is { } b)
            {
                try { await _ch.Execute($"INSERT INTO {_ch.Db}.metrics (ts, name, service, env, host, kind, unit, value, count, attrs, project) FORMAT JSONEachRow\n{b.Text}", ct, Once(b) + "&max_partitions_per_insert_block=0", shard: b.Shard(_ch.Pick)); }
                catch (Exception e) { b.Failed(e); throw; }
                _metricBatch = null;
            }
        }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or IOException or TaskCanceledException)
        {
            if (!ct.IsCancellationRequested) _log.LogWarning("Processing counts were not saved, will retry: {Error}", e.Message.Split('\n')[0]);
        }
    }

    private static string Once(Batch b) => $"&async_insert=0&insert_deduplicate=1&insert_deduplication_token={b.Token}";

    private Batch? Counts()
    {
        var sb = new StringBuilder();
        var day = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var (rule, c) in _counts)
        {
            var (matched, dropped, failed) = (Interlocked.Exchange(ref c.Matched, 0), Interlocked.Exchange(ref c.Dropped, 0), Interlocked.Exchange(ref c.Failed, 0));
            if (matched + dropped + failed > 0) sb.Append(JsonSerializer.Serialize(new { day, rule, matched, dropped, failed })).Append('\n');
        }

        return sb.Length == 0 ? null : new(sb.ToString(), Guid.NewGuid().ToString("N"));
    }

    private Batch? Points()
    {
        if (_series.IsEmpty) return null;
        ConcurrentDictionary<Series, long> taken;
        _swap.EnterWriteLock();
        try { taken = _series; _series = new(); }
        finally { _swap.ExitWriteLock(); }
        var sb = new StringBuilder();
        foreach (var (k, n) in taken)
            sb.Append("{\"ts\":\"").Append(k.Minute.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("\",\"name\":").Append(JsonSerializer.Serialize(k.Name, Json.Relaxed)).Append(",\"service\":").Append(JsonSerializer.Serialize(k.Service, Json.Relaxed))
                .Append(",\"env\":").Append(JsonSerializer.Serialize(k.Env, Json.Relaxed)).Append(",\"host\":\"\",\"kind\":\"delta\",\"unit\":\"\",\"value\":").Append(n).Append(",\"count\":1,\"attrs\":").Append(k.Labels).Append(",\"project\":").Append(JsonSerializer.Serialize(k.Project, Json.Relaxed)).Append("}\n");
        return new(sb.ToString(), Guid.NewGuid().ToString("N"));
    }
}
