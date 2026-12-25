namespace LogServer.Ingest;

/// <summary>Kaynağı ne olursa olsun (OTLP, CLEF, JSON) işlenen tek log biçimi.</summary>
public sealed class LogEvent
{
    public DateTime Timestamp;
    /// <summary>DateTime 100 nanosaniyeden küçüğünü tutamaz; kalanı burada, 0-99.</summary>
    public byte Nanos;
    public string Level = "info";
    /// <summary>Gönderenin anahtarından gelir. Logun içindeki değere yalnızca birden çok projeye yazabilen anahtarda bakılır.</summary>
    public string Project = "";
    public string Service = "unknown";
    public string Env = "";
    public string Host = "";
    public string Version = "";
    public string Commit = "";
    public string Message = "";

    /// <summary>SDK'nın gönderdiği mesaj şablonu. Boşsa kalıp mesajdan çıkarılır.</summary>
    public string Template = "";
    public string TraceId = "";
    public string SpanId = "";
    public string ExceptionType = "";
    public string Exception = "";
    public string SourceFile = "";
    public uint SourceLine;
    public string SourceFunction = "";
    public double DurationMs = double.NaN;
    public readonly List<KeyValuePair<string, string>> Attributes = [];

    /// <summary>Seviye ve zaman gönderenden mi geldi, yoksa varsayılan mı?</summary>
    public bool LevelKnown, TimeKnown;

    /// <summary>Gönderenin verdiği gruplama anahtarı. Doluysa kalıp metinden değil bundan belirlenir.</summary>
    public string Group = "";
    /// <summary>Hatanın yeri gönderenden geldi; stack metninde aranmaz.</summary>
    public bool Placed;

    public ulong Id;
    public ulong PatternId;

    /// <summary>Seviye adlarını tek biçime indirir.</summary>
    public static string NormalizeLevel(ReadOnlySpan<char> level)
    {
        if (level.IsEmpty) return "info";
        return char.ToLowerInvariant(level[0]) switch
        {
            't' or 'v' => "trace",
            'd' => "debug",
            'w' => "warn",
            'f' or 'p' => "fatal",
            'c' => "fatal",
            'a' => "fatal",
            'e' => level.Length > 1 && char.ToLowerInvariant(level[1]) == 'm' ? "fatal" : "error",
            's' => level.StartsWith("sev", StringComparison.OrdinalIgnoreCase) ? "error" : "info",
            _ => "info",
        };
    }

    /// <summary>Boş gelen alanlar saklanmaz; mesaj şablonunda yerleri boş kalsın diye adları tutulur.</summary>
    internal List<string>? Blank;

    /// <summary>Uygulamanın kimliği de, cümlenin içinde geçen bir değer de olabilen adlar. Noktalı standart adlar hep kimliktir.</summary>
    internal static bool Ambiguous(string key) => key is "service" or "Service" or "Application" or "ServiceName" or "service_name" or "app" or "AppName" or "app_name" or "ApplicationName"
        or "env" or "Env" or "environment" or "Environment" or "EnvironmentName" or "host" or "Host" or "MachineName" or "hostname" or "version" or "Version" or "ApplicationVersion";

    /// <summary>OTLP satırındaki alan: kaynağın bildirdiği kimliği ezmez, alan olarak kalır.</summary>
    public void SetOnRecord(string key, string value)
    {
        if (value.Length > 0 && Ambiguous(key) && (key[0] is 's' or 'S' or 'a' or 'A' && !key.EndsWith("Version", StringComparison.Ordinal) ? Service != "unknown" : key[0] is 'e' or 'E' ? Env.Length > 0 : key[0] is 'h' or 'H' or 'M' ? Host.Length > 0 : Version.Length > 0))
            Attributes.Add(new(key, value));
        else Set(key, value);
    }

    /// <summary>Bilinen alan adlarını ilgili kolona, kalanları özniteliklere yazar.</summary>
    public void Set(string key, string value)
    {
        if (value.Length == 0) { (Blank ??= []).Add(key); return; }
        switch (key)
        {
            case "service.name" or "service" or "Service" or "Application" or "ServiceName" or "service_name" or "app": Service = value; return;
            // Seq kullanan .NET uygulamalarında yaygın ad; asıl servis adı varsa onu ezmez, alan olarak kalır
            case "AppName" or "app_name" or "ApplicationName" when Service == "unknown": Service = value; return;
            case "deployment.environment" or "deployment.environment.name" or "deployment_environment" or "env" or "Env" or "environment" or "Environment" or "EnvironmentName": Env = value; return;
            case "host.name" or "host" or "Host" or "MachineName" or "hostname": Host = value; return;
            case "service.version" or "version" or "Version" or "ApplicationVersion": Version = value; return;
            case "vcs.ref.head.revision" or "vcs.revision" or "commit" or "Commit" or "git.commit.sha": Commit = value; return;
            case "log.level": Level = NormalizeLevel(value); LevelKnown = true; return;
            case "exception.type" or "error.type": ExceptionType = value; return;
            // Binlerce kez yinelenen alan her seferinde bütün metni yeniden kopyalatmasın
            case "exception.stacktrace" or "error.stack_trace" or "exception.message" or "error.message" when Exception.Length > 100_000: return;
            case "exception.stacktrace" or "error.stack_trace": Exception = Exception.Length == 0 || value.Contains(Exception, StringComparison.Ordinal) ? value : Exception + "\n" + value; return;
            case "exception.message" or "error.message": if (Exception.Length == 0) Exception = value; else if (!Exception.Contains(value, StringComparison.Ordinal)) Exception = value + "\n" + Exception; return;
            case "code.file.path" or "code.filepath" or "SourceFile" or "log.origin.file.name": SourceFile = value; return;
            case "code.line.number" or "code.lineno" or "SourceLine" or "log.origin.file.line": _ = uint.TryParse(value, out SourceLine); return;
            case "code.function.name" or "code.function" or "log.origin.function": SourceFunction = value; return;
            case "message_template.text" or "{OriginalFormat}" or "log.template": Template = value; return;
            case "TraceId" or "trace_id" or "trace.id": TraceId = value; return;
            case "SpanId" or "span_id" or "span.id": SpanId = value; return;
        }

        if (double.IsNaN(DurationMs) && key is "duration_ms" or "ElapsedMilliseconds" or "Elapsed" or "http.server.request.duration_ms" or "elapsed_ms"
            && double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var ms)) DurationMs = ms;
        Attributes.Add(new(key, value));
    }
}

/// <summary>Gönderenin hatası: istek 400 ile reddedilir, yeniden denenmez.</summary>
public sealed class BadPayloadException(string message) : Exception(message);
