namespace LogServer.Hosts;

/// <summary>Sunucu metriklerinin tek biçime indirildiği yer. Ajanın ve OpenTelemetry Collector'ın (hostmetrics, docker_stats) adları aynı satırlara düşer.</summary>
public static class HostSql
{
    public const string Cpu = "system.cpu.utilization", Memory = "system.memory.usage", MemoryLimit = "system.memory.limit", MemoryShare = "system.memory.utilization", Swap = "system.paging.usage", Disk = "system.filesystem.usage", DiskShare = "system.filesystem.utilization",
        DiskIo = "system.disk.io", NetIo = "system.network.io", Uptime = "system.uptime", Load = "system.cpu.load_average.", Cores = "system.cpu.logical.count", Temperature = "hw.temperature",
        BoxCpu = "container.cpu.utilization", BoxMemory = "container.memory.usage", BoxLimit = "container.memory.limit", BoxNet = "container.network.io", BoxUptime = "container.uptime", BoxRestarts = "container.restarts", BoxState = "container.state";

    /// <summary>Başından beri birikenler; hızları ardışık iki değerin farkıdır.</summary>
    public static readonly string[] Counters = [DiskIo, NetIo, BoxNet];
    private static readonly string[] Names = [Cpu, Load + "1m", Load + "5m", Load + "15m", Cores, Memory, MemoryLimit, MemoryShare, Swap, Disk, DiskShare, DiskIo, NetIo, Uptime, Temperature, "hw.gpu.utilization", "hw.gpu.memory.usage",
        BoxCpu, BoxMemory, BoxLimit, BoxNet, BoxUptime, BoxRestarts, BoxState, "container.memory.usage.total", "container.memory.usage.limit", "container.network.io.usage.rx_bytes", "container.network.io.usage.tx_bytes"];

    internal static string List(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"'{n}'"));

    /// <summary>Metrik tablosuna yazılan her partiden özetleri dolduran görünümler. Okuma ham metriklere hiç gitmez.</summary>
    public static IEnumerable<(string Table, string Query)> Views(string db)
    {
        // Collector işlemciyi çekirdek ve durum başına yollar: boşta geçenin tersi alınır, çekirdekler ortalanır. docker_stats işlemciyi yüzde olarak verir, ajan 1 = bir çekirdek
        const string value = $"multiIf(name = '{Cpu}' AND attrs['state'] = 'idle', 1 - value, name = '{BoxCpu}' AND attrs['container.runtime'] != '' AND attrs['ringpine.agent.version'] = '', value / 100, value)";
        const string keys = $"""
            if(startsWith(name, 'container.'), if(attrs['container.name'] != '', attrs['container.name'], substring(attrs['container.id'], 1, 12)), '') AS container,
                   transform(toString(name), ['container.memory.usage.total', 'container.memory.usage.limit', 'container.network.io.usage.rx_bytes', 'container.network.io.usage.tx_bytes'], ['{BoxMemory}', '{BoxLimit}', '{BoxNet}', '{BoxNet}'], toString(name)) AS metric,
                   multiIf(name IN ('{Disk}', '{DiskShare}'), attrs['mountpoint'], name IN ('{DiskIo}', '{NetIo}'), attrs['device'], startsWith(name, 'container.network.io'), attrs['interface'], startsWith(name, 'hw.'), if(attrs['name'] != '', attrs['name'], attrs['hw.name']), '') AS item,
                   multiIf(name IN ('{Memory}', '{Swap}', '{Disk}'), attrs['state'], name IN ('{DiskIo}', '{NetIo}', '{BoxNet}'), attrs['direction'], endsWith(name, '.rx_bytes'), 'receive', endsWith(name, '.tx_bytes'), 'transmit', '') AS part
            """;
        var where = $"WHERE host != '' AND name IN ({List(Names)}) AND NOT (name = '{Cpu}' AND attrs['state'] NOT IN ('', 'idle')) AND NOT (name = '{MemoryShare}' AND attrs['state'] NOT IN ('', 'used')) AND NOT (startsWith(name, 'container.') AND attrs['container.name'] = '' AND attrs['container.id'] = '')";
        foreach (var (table, minute) in new[] { ("host_minutes", "toStartOfMinute(ts)"), ("host_tens", "toStartOfTenMinutes(ts)") })
            yield return (table, $"""
                SELECT project, service, host, {keys},
                       {minute} AS minute, count() AS n, sum({value}) AS total, max({value}) AS peak, argMaxState({value}, ts) AS latest, max(ts) AS at
                FROM {db}.metrics {where} GROUP BY project, service, host, container, metric, item, part, minute
                """);
        // Görülme zamanı sunucuya varış anıdır: saati şaşmış makine ayaktayken kapalı sayılmaz. Gelecekten gelen değer de saat düzelince son değer olarak kalmasın
        const string order = "least(ts, now64(3, 'UTC'))";
        yield return ("host_now", $"""
            SELECT project, service, host, {keys},
                   max(now64(3, 'UTC')) AS seen, argMaxState({value}, {order}) AS latest, argMaxState(toJSONString(attrs), {order}) AS info
            FROM {db}.metrics {where} GROUP BY project, service, host, container, metric, item, part
            """);
    }

    private static readonly HashSet<string> Box = ["container.name", "container.id", "container.image.name", "container.runtime", "container.hostname", "ringpine.agent.version"], Machine = ["host.id", "host.arch", "os.type", "os.description", "ringpine.agent.version"];

    /// <summary>Kaynağın metrik satırına da yazılacak bilgileri. Sunucu ya da kapsayıcı değilse null: uygulama metriklerinde hiçbir şey ayrılmaz.</summary>
    public static Dictionary<string, string>? Tags(List<KeyValuePair<string, string>> resource)
    {
        Dictionary<string, string>? d = null;
        foreach (var (k, v) in resource)
            if (Box.Contains(k) || Machine.Contains(k)) (d ??= [])[k] = v.Length > 300 ? v[..300] : v;
        return d;
    }

    public static void Tag(string metric, Dictionary<string, string> tags, Dictionary<string, string> attrs)
    {
        var want = metric.StartsWith("container.", StringComparison.Ordinal) ? Box : metric == Uptime ? Machine : null;
        if (want is null) return;
        foreach (var (k, v) in tags) if (want.Contains(k)) attrs.TryAdd(k, k == "container.id" && v.Length > 12 ? v[..12] : v);
    }

    // ---- hangi parça gösterilir

    /// <summary>Sanal ve geri döngü kartları toplam ağ hızına girmez.</summary>
    public static bool RealCard(string device) => device != "lo" && !device.StartsWith("Loopback", StringComparison.OrdinalIgnoreCase) && !Virtual.Any(p => device.StartsWith(p, StringComparison.Ordinal));
    private static readonly string[] Virtual = ["veth", "br-", "docker", "cni", "flannel", "cali", "virbr", "tap", "tun", "vnet", "lxc", "kube"];

    /// <summary>Her zaman dolu görünen ya da başka diskin aynısı olan yerler.</summary>
    public static bool RealDisk(string mount) => !Fake.Any(p => mount == p.TrimEnd('/') || mount.StartsWith(p, StringComparison.Ordinal));
    private static readonly string[] Fake = ["/snap/", "/var/lib/docker/", "/var/lib/containers/", "/var/lib/kubelet/", "/run/", "/sys/", "/proc/", "/dev/", "/System/Volumes/", "/etc/"];

    /// <summary>Diskin kendisi varken bölümleri (sda1, nvme0n1p2) toplama girmez, yoksa her bayt iki kez sayılır.</summary>
    public static bool Whole(string device, IReadOnlyCollection<string> all) => !all.Any(d => d.Length < device.Length && d.Length > 0 && device.StartsWith(d, StringComparison.Ordinal) && (device[d.Length] == 'p' && char.IsDigit(d[^1]) ? device[(d.Length + 1)..] : char.IsDigit(d[^1]) ? "x" : device[d.Length..]).All(char.IsDigit));
}
