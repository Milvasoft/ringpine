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
    /// <summary>Adres yoklamalarının sonuçları. İşlerin haberleri her zaman 400 gün saklanır.</summary>
    public int MonitorRetentionDays = 90;
    public long QueueMaxBytes = 10L << 30;
    public long MinFreeDiskBytes = 1L << 30;
    public int SegmentBytes = 24 << 20;
    public int FlushMs = 1000;
    /// <summary>Az satır gelirken ve kimse bakmıyorken satırların veritabanına en geç ne kadar sonra gittiği. 0: hep <see cref="FlushMs"/>.</summary>
    public int FlushQuietMs;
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
    public string AiUrl = "";
    /// <summary>Veritabanındaki sırları şifreler; kaybolursa sırlar yeniden girilir.</summary>
    public string SecretKey = "";
    /// <summary>Sunucu yalnızca bir ters vekilin arkasından erişiliyorsa açılır: istemci adresi ve https bilgisi X-Forwarded-* başlıklarından okunur.</summary>
    public bool TrustProxy;
    /// <summary>Uyarı kuralları bu aralıkla denetlenir.</summary>
    public int AlertSeconds = 30;
    public int JanitorSeconds = 15;
    /// <summary>Sunucu ölçümlerinin dakikalık ve on dakikalık özetleri bu kadar gün saklanır.</summary>
    public int HostMinuteDays = 14, HostDays = 180;

    /// <summary>GELF için UDP ve TCP kapısı; 0 kapalı. Bu kapı anahtar sormaz.</summary>
    public int GelfPort;
    public string GelfProject = "";

    /// <summary>Syslog kapıları (biri UDP ve TCP, diğeri TLS); 0 kapalı. Anahtar verilirse proje ve kota ondan, verilmezse projeden gelir.</summary>
    public int SyslogPort, SyslogTlsPort;
    public string SyslogProject = "", SyslogKey = "", SyslogTimeZone = "UTC";
    /// <summary>Fluentd ve Fluent Bit'in "forward" kapıları; anahtar verilirse gönderen onu paylaşılan anahtar olarak kanıtlar.</summary>
    public int ForwardPort, ForwardTlsPort;
    public string ForwardProject = "", ForwardKey = "";
    /// <summary>TLS kapılarının PEM dosyaları. İstemci otoritesi verilirse yalnızca onun imzaladığı sertifikayla bağlanılır.</summary>
    public string ListenTlsCert = "", ListenTlsKey = "", ListenTlsClientCa = "";

    /// <summary>Yedeklerin gideceği yer: S3 uyumlu depo ya da veritabanıyla ortak klasör. İkisi de boşsa yedek kapalıdır.</summary>
    public string BackupS3Url = "", BackupS3Key = "", BackupS3Secret = "", BackupS3Region = "us-east-1", BackupDir = "";

    /// <summary>/metrics adresi yalnızca anahtarı verilmişse ya da açıkça açılmışsa cevap verir.</summary>
    public string MetricsToken = "";
    public bool Metrics;
    /// <summary>Güvenlik kurallarını (izinli ağlar, zorunlu ikinci adım) uygulamaz. Kendini dışarıda bırakan yönetici içindir.</summary>
    public bool PolicyOff;
    /// <summary>Kapatılırsa /status altındaki sayfalar arayüzden de açılamaz.</summary>
    public bool StatusPages = true;

    /// <summary>Bu kadar gün ne yüklenen ne kullanılan source map silinir. Sınır, sıkıştırılmış toplam boyuttur.</summary>
    public int SourceMapDays = 90;
    /// <summary>iOS ve Android sembolleri: eski bir uygulama sürümü telefonlarda aylarca kalır.</summary>
    public int SymbolDays = 365;
    public long SourceMapMaxBytes = 5L << 30;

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
        x.MonitorRetentionDays = (int)Math.Clamp(L("MONITOR_RETENTION_DAYS", x.MonitorRetentionDays), 1, 3650);
        x.HostMinuteDays = (int)Math.Clamp(L("HOST_MINUTE_DAYS", x.HostMinuteDays), 1, 3650);
        x.HostDays = (int)Math.Clamp(L("HOST_DAYS", x.HostDays), 1, 3650);
        x.QueueMaxBytes = L("QUEUE_MAX_MB",x.QueueMaxBytes >> 20) << 20;
        x.MinFreeDiskBytes = L("MIN_FREE_DISK_MB", x.MinFreeDiskBytes >> 20) << 20;
        x.SegmentBytes = (int)L("SEGMENT_MB", x.SegmentBytes >> 20) << 20;
        x.FlushMs = (int)L("FLUSH_MS", x.FlushMs);
        // Yalnızca giriş yapan sunucu, başka bir sunucudan loglara bakıldığını bilemez. Süreyi kendi seçen de onu bekler
        x.FlushQuietMs = (int)Math.Clamp(L("FLUSH_QUIET_MS", x.Role == "all" && S("FLUSH_MS", "").Length == 0 ? 5000 : 0), 0, 60_000);
        x.Shippers = (int)Math.Clamp(L("SHIPPERS", x.Shippers), 1, 16);
        x.MaxBodyBytes = (int)L("MAX_BODY_MB", x.MaxBodyBytes >> 20) << 20;
        x.MaxInFlightBytes = L("MAX_INFLIGHT_MB", x.MaxInFlightBytes >> 20) << 20;
        x.PatternsPerService = (int)L("PATTERNS_PER_SERVICE", x.PatternsPerService);
        x.MaskPersonal = B("MASK_PERSONAL", true);
        x.MaskKey = S("MASK_KEY", "");
        x.OpenIngest = B("OPEN_INGEST", false);
        x.AiKey = S("AI_KEY", "");
        x.AiModel = S("AI_MODEL", "");
        x.AiUrl = S("AI_URL", "");
        x.SecretKey = S("SECRET_KEY", "");
        x.TrustProxy = B("TRUST_PROXY", false);
        x.AlertSeconds = (int)Math.Clamp(L("ALERT_SECONDS", x.AlertSeconds), 2, 3600);
        x.GelfPort = (int)Math.Clamp(L("GELF_PORT", 0), 0, 65535);
        x.GelfProject = S("GELF_PROJECT", "");
        x.SyslogPort = (int)Math.Clamp(L("SYSLOG_PORT", 0), 0, 65535);
        x.SyslogTlsPort = (int)Math.Clamp(L("SYSLOG_TLS_PORT", 0), 0, 65535);
        x.SyslogProject = S("SYSLOG_PROJECT", "");
        x.SyslogKey = S("SYSLOG_KEY", "");
        x.SyslogTimeZone = S("SYSLOG_TIMEZONE", x.SyslogTimeZone);
        x.ForwardPort = (int)Math.Clamp(L("FORWARD_PORT", 0), 0, 65535);
        x.ForwardTlsPort = (int)Math.Clamp(L("FORWARD_TLS_PORT", 0), 0, 65535);
        x.ForwardProject = S("FORWARD_PROJECT", "");
        x.ForwardKey = S("FORWARD_KEY", "");
        x.ListenTlsCert = S("LISTEN_TLS_CERT", "");
        x.ListenTlsKey = S("LISTEN_TLS_KEY", "");
        x.ListenTlsClientCa = S("LISTEN_TLS_CLIENT_CA", "");
        x.BackupS3Url = S("BACKUP_S3_URL", "");
        x.BackupS3Key = S("BACKUP_S3_KEY", "");
        x.BackupS3Secret = S("BACKUP_S3_SECRET", "");
        x.BackupS3Region = S("BACKUP_S3_REGION", x.BackupS3Region);
        x.BackupDir = S("BACKUP_DIR", "");
        x.SourceMapDays = (int)Math.Clamp(L("SOURCEMAP_DAYS", x.SourceMapDays), 1, 3650);
        x.SymbolDays = (int)Math.Clamp(L("SYMBOL_DAYS", x.SymbolDays), 1, 3650);
        x.SourceMapMaxBytes = Math.Max(1, L("SOURCEMAP_MAX_MB", x.SourceMapMaxBytes >> 20)) << 20;
        x.MetricsToken = S("METRICS_TOKEN", "");
        x.Metrics = B("METRICS", x.MetricsToken.Length > 0);
        x.PolicyOff = B("POLICY_OFF", false);
        x.StatusPages = B("STATUS_PAGES", true);
        x.JanitorSeconds = (int)Math.Clamp(L("JANITOR_SECONDS", x.JanitorSeconds), 1, 3600);
        if (!System.Text.RegularExpressions.Regex.IsMatch(x.Database, "^[A-Za-z_][A-Za-z0-9_]*$")) throw new InvalidOperationException("invalid database name");
        if (x.ClickHouseUrl.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is var urls && (urls.Length == 0 || urls.Any(u => !Uri.TryCreate(u, UriKind.Absolute, out var a) || a.Scheme is not ("http" or "https")))) throw new InvalidOperationException($"{Prefix}CLICKHOUSE_URL must be an address like http://host:8123, or several of them: ',' between replicas, ';' between shards");
        if (!System.Text.RegularExpressions.Regex.IsMatch(x.ClickHouseCluster, "^[A-Za-z0-9_-]+$")) throw new InvalidOperationException("invalid cluster name");
        if (x.Role is not ("all" or "ingest" or "query")) throw new InvalidOperationException($"{Prefix}ROLE must be all, ingest or query");
        if (x.RetentionDays is < 1 or > 3650) throw new InvalidOperationException($"{Prefix}RETENTION_DAYS must be between 1 and 3650");
        return x;
    }
}
