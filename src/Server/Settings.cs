namespace LogServer;

/// <summary>Tüm ayarlar ortam değişkeninden gelir; önek markadan türetilir (ör. RINGPINE_RETENTION_DAYS).</summary>
public sealed class Settings
{
    public static readonly string Brand = typeof(Settings).Assembly.GetName().Name!.Split('.')[0];
    public static readonly string Prefix = Brand.ToUpperInvariant() + "_";

    /// <summary>Birden çok adres küme demektir: "," aynı veriyi tutan kopyaları, ";" veriyi paylaşan parçaları ayırır.</summary>
    public string ClickHouseUrl = "http://localhost:8123";
    /// <summary>Birden çok parça varsa, ClickHouse ayarındaki (remote_servers) kümenin adı.</summary>
    public string ClickHouseCluster = Brand.ToLowerInvariant();
    public string ClickHouseUser = "default";
    public string ClickHousePassword = "";
    public string Database = "logs";
    public string DataDir = "data";
    public string Role = "all";
    public string AdminPassword = "";
    public string IngestKey = "";
    public int RetentionDays = 30;
    public int PatternRetentionDays = 400;
    public long QueueMaxBytes = 10L << 30;
    public long MinFreeDiskBytes = 1L << 30;
    public int SegmentBytes = 24 << 20;
    public int FlushMs = 1000;
    public int Shippers = 2;
    public int MaxBodyBytes = 32 << 20;
    public long MaxInFlightBytes = 512L << 20;
    public int MaxFieldLength = 65536;
    public int MaxAttributes = 128;
    public int PatternsPerService = 5000;
    public bool MaskPersonal = true;
    public string MaskKey = "";
    public bool OpenIngest;
    public string AiKey = "";
    public string AiModel = "";
    /// <summary>Veritabanındaki sırları şifreler; kaybolursa sırlar yeniden girilir.</summary>
    public string SecretKey = "";
    /// <summary>Sunucu yalnızca bir ters vekilin arkasından erişiliyorsa açılır: istemci adresi ve https bilgisi X-Forwarded-* başlıklarından okunur.</summary>
    public bool TrustProxy;
    /// <summary>Uyarı kuralları bu aralıkla denetlenir.</summary>
    public int AlertSeconds = 30;
    public int JanitorSeconds = 15;

    /// <summary>GELF için UDP ve TCP kapısı; 0 kapalı. Bu kapı anahtar sormaz.</summary>
    public int GelfPort;
    public string GelfProject = "";

    /// <summary>Yedeklerin gideceği yer: S3 uyumlu depo ya da veritabanıyla ortak klasör. İkisi de boşsa yedek kapalıdır.</summary>
    public string BackupS3Url = "", BackupS3Key = "", BackupS3Secret = "", BackupS3Region = "us-east-1", BackupDir = "";

    public bool Ingests => Role is "all" or "ingest";
    public bool Queries => Role is "all" or "query";

    public static Settings Load(IConfiguration c)
    {
        string S(string k, string d) => c[Prefix + k] is { Length: > 0 } v ? v : d;
        long L(string k, long d) => long.TryParse(c[Prefix + k], out var v) ? v : d;
        bool B(string k, bool d) => c[Prefix + k] is { Length: > 0 } v ? v is "1" or "true" or "on" or "yes" : d;
        var x = new Settings();
        x.ClickHouseUrl = S("CLICKHOUSE_URL", x.ClickHouseUrl).TrimEnd('/');
        x.ClickHouseCluster = S("CLICKHOUSE_CLUSTER", x.ClickHouseCluster);
        x.ClickHouseUser = S("CLICKHOUSE_USER", x.ClickHouseUser);
        x.ClickHousePassword = S("CLICKHOUSE_PASSWORD", x.ClickHousePassword);
        x.Database = S("DATABASE", x.Database);
        x.DataDir = S("DATA_DIR", x.DataDir);
        x.Role = S("ROLE", x.Role);
        x.AdminPassword = S("ADMIN_PASSWORD", "");
        x.IngestKey = S("INGEST_KEY", "");
        x.RetentionDays = (int)L("RETENTION_DAYS", x.RetentionDays);
        x.PatternRetentionDays = (int)L("PATTERN_RETENTION_DAYS", x.PatternRetentionDays);
        x.QueueMaxBytes = L("QUEUE_MAX_MB", x.QueueMaxBytes >> 20) << 20;
        x.MinFreeDiskBytes = L("MIN_FREE_DISK_MB", x.MinFreeDiskBytes >> 20) << 20;
        x.SegmentBytes = (int)L("SEGMENT_MB", x.SegmentBytes >> 20) << 20;
        x.FlushMs = (int)L("FLUSH_MS", x.FlushMs);
        x.Shippers = (int)Math.Clamp(L("SHIPPERS", x.Shippers), 1, 16);
        x.MaxBodyBytes = (int)L("MAX_BODY_MB", x.MaxBodyBytes >> 20) << 20;
        x.MaxInFlightBytes = L("MAX_INFLIGHT_MB", x.MaxInFlightBytes >> 20) << 20;
        x.PatternsPerService = (int)L("PATTERNS_PER_SERVICE", x.PatternsPerService);
        x.MaskPersonal = B("MASK_PERSONAL", true);
        x.MaskKey = S("MASK_KEY", "");
        x.OpenIngest = B("OPEN_INGEST", false);
        x.AiKey = S("AI_KEY", "");
        x.AiModel = S("AI_MODEL", "");
        x.SecretKey = S("SECRET_KEY", "");
        x.TrustProxy = B("TRUST_PROXY", false);
        x.AlertSeconds = (int)Math.Clamp(L("ALERT_SECONDS", x.AlertSeconds), 2, 3600);
        x.GelfPort = (int)Math.Clamp(L("GELF_PORT", 0), 0, 65535);
        x.GelfProject = S("GELF_PROJECT", "");
        x.BackupS3Url = S("BACKUP_S3_URL", "");
        x.BackupS3Key = S("BACKUP_S3_KEY", "");
        x.BackupS3Secret = S("BACKUP_S3_SECRET", "");
        x.BackupS3Region = S("BACKUP_S3_REGION", x.BackupS3Region);
        x.BackupDir = S("BACKUP_DIR", "");
        x.JanitorSeconds = (int)Math.Clamp(L("JANITOR_SECONDS", x.JanitorSeconds), 1, 3600);
        if (!System.Text.RegularExpressions.Regex.IsMatch(x.Database, "^[A-Za-z_][A-Za-z0-9_]*$")) throw new InvalidOperationException("invalid database name");
        if (x.ClickHouseUrl.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is var urls && (urls.Length == 0 || urls.Any(u => !Uri.TryCreate(u, UriKind.Absolute, out var a) || a.Scheme is not ("http" or "https")))) throw new InvalidOperationException($"{Prefix}CLICKHOUSE_URL must be an address like http://host:8123, or several of them: ',' between replicas, ';' between shards");
        if (!System.Text.RegularExpressions.Regex.IsMatch(x.ClickHouseCluster, "^[A-Za-z0-9_-]+$")) throw new InvalidOperationException("invalid cluster name");
        if (x.Role is not ("all" or "ingest" or "query")) throw new InvalidOperationException($"{Prefix}ROLE must be all, ingest or query");
        if (x.RetentionDays is < 1 or > 3650) throw new InvalidOperationException($"{Prefix}RETENTION_DAYS must be between 1 and 3650");
        return x;
    }
}
