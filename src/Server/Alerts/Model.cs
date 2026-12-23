namespace LogServer.Alerts;

/// <param name="Kind">email, slack, teams, gchat, telegram, webhook, pagerduty, discord, mattermost, ntfy, crewhall, notifike</param>
/// <param name="Target">Adres: webhook adresi (sır sayılır), Telegram sohbeti ya da e-posta alıcıları.</param>
/// <param name="Secret">Webhook imza anahtarı, Telegram bot anahtarı, Notifike API anahtarı ya da SMTP parolası.</param>
/// <param name="Via">Notifike ile giden mesajın türü: email, sms, push, whatsapp. Alıcılar <paramref name="To"/> içindedir.</param>
/// <param name="Headers">Webhook'a eklenen başlıklar, "Ad: değer" satırları (korunmuş).</param>
/// <param name="Body">Webhook'un gövde şablonu; boşsa hazır JSON gider.</param>
/// <param name="Project">Doluysa kanal yalnızca bu projede kullanılır ve projenin uyarılarını yönetenler onu değiştirebilir.</param>
/// <param name="Inner">Yönetici kaydettiyse iç ağdaki adreslere de gidebilir.</param>
public sealed record Channel(string Id, string Kind, string Name, bool Enabled, string Target, string Secret, string Host = "", int Port = 0, string UserName = "", string From = "", string Security = "starttls",
    string Via = "", string To = "", string Template = "", string Headers = "", string Body = "", string? Project = null, bool Inner = true)
{
    public bool Serves(string? project) => Project is null || Project == project;
}

/// <summary>Süre içinde kimse üstlenmezse bildirimin gideceği ikinci kanallar.</summary>
public sealed record Escalation(int Minutes, string[] Channels);

/// <param name="Kind">new_error: hiç görülmemiş hata. above/below: aramaya uyan satır sayısı eşiği. metric_above/metric_below: süre ya da metrik eşiği. anomaly: önceki günlerin aynı saatinden belirgin fark. host: makine ya da kapsayıcı sorunu. system: sunucunun kendi sorunu.</param>
/// <param name="Project">null: bütün projeler. Servisle birlikte kuralın baktığı yeri belirler.</param>
/// <param name="MutedUntil">Bu zamana kadar kural çalışmaz.</param>
/// <param name="Channels">Bildirimin ayrıca gideceği kanallar. Arayüzdeki zil her zaman çalar.</param>
public sealed record Rule(string Id, string Name, string Kind, bool Enabled, string Query, string Service, string Env, double Threshold, int Minutes, string[] Channels, string? Project = null, Query.Measure? Measure = null, DateTime? MutedUntil = null, Escalation? Escalate = null, Monitors.AnomalySetting? Anomaly = null, Hosts.HostRule? Host = null)
{
    public bool Muted => MutedUntil > DateTime.UtcNow;
    /// <summary>Kuralın baktığı loglar.</summary>
    public Access.Scope Scope => Project is null && Service.Length == 0 ? Access.Scope.All : new([new(Project ?? "*", Service.Length > 0 ? [Service] : [])]);
    public static readonly Rule[] Defaults =
    [
        new("new-errors", "New errors", "new_error", true, "", "", "", 0, 5, []),
        new("server", "Log server trouble", "system", true, "", "", "", 0, 5, []),
    ];
}
