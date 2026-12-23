using System.Globalization;
using LogServer.Access;
using LogServer.Alerts;

namespace LogServer.Monitors;

/// <summary>Kanallara giden bildirimlerin metni. Arayüzdeki zil aynı veriyi kendi dilinde yazar.</summary>
public static class MonitorText
{
    public static (string Title, List<string> Lines, string Path) Of(Notice n, string language)
    {
        var d = n.Data;
        string L(string en, string tr, string zh, string fr) => language switch { "tr" => tr, "zh" => zh, "fr" => fr, _ => en };
        static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        static string At(DateTime? t) => t?.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) ?? "";
        var over = n.Status == "resolved";
        var lines = new List<string>();
        var where = (d.Project is "" or "*" ? "" : d.Project + "/") + d.Service + (d.Env.Length > 0 ? $" ({d.Env})" : "");
        var project = d.Project == "*" ? "" : "&project=" + Uri.EscapeDataString(Project.Shown(d.Project));
        string title, path;
        switch (d.Kind)
        {
            case "heartbeat":
                title = over ? L($"Job is running again: {d.Rule}", $"İş yeniden çalışıyor: {d.Rule}", $"任务已恢复运行：{d.Rule}", $"La tâche fonctionne à nouveau : {d.Rule}") : d.Problem switch
                {
                    "failed" => L($"Job failed: {d.Rule}", $"İş başarısız oldu: {d.Rule}", $"任务失败：{d.Rule}", $"Échec de la tâche : {d.Rule}"),
                    "long" => L($"Job runs too long: {d.Rule}", $"İş çok uzun sürüyor: {d.Rule}", $"任务运行时间过长：{d.Rule}", $"La tâche dure trop longtemps : {d.Rule}"),
                    _ => L($"Job did not run: {d.Rule}", $"İş çalışmadı: {d.Rule}", $"任务未运行：{d.Rule}", $"La tâche ne s’est pas exécutée : {d.Rule}"),
                };
                if (!over)
                {
                    if (d.Problem == "missing") lines.Add(L($"Expected at {At(d.From)}, last heard from it at {At(d.To)}.", $"Beklenen zaman {At(d.From)}, son haber {At(d.To)}.", $"预期时间 {At(d.From)}，最近一次上报 {At(d.To)}。", $"Attendue le {At(d.From)}, dernier signal le {At(d.To)}."));
                    if (d.Problem == "long") lines.Add(L($"Started at {At(d.To)}, limit {d.Minutes} minutes.", $"Başlangıç {At(d.To)}, sınır {d.Minutes} dakika.", $"开始于 {At(d.To)}，上限 {d.Minutes} 分钟。", $"Démarrée le {At(d.To)}, limite {d.Minutes} minutes."));
                    if (d.Problem == "failed" && d.Count > 0) lines.Add(L("Exit code: ", "Çıkış kodu: ", "退出码：", "Code de sortie : ") + F(d.Count));
                    if (d.Detail.Length > 0) lines.Add(d.Detail.Length > 500 ? d.Detail[..500] + "…" : d.Detail);
                }

                path = "/monitors?tab=heartbeats" + project;
                break;
            case "uptime":
                title = over ? L($"Reachable again: {d.Rule}", $"Yeniden erişiliyor: {d.Rule}", $"已恢复访问：{d.Rule}", $"De nouveau joignable : {d.Rule}") : L($"Not reachable: {d.Rule}", $"Erişilemiyor: {d.Rule}", $"无法访问：{d.Rule}", $"Injoignable : {d.Rule}");
                lines.Add(d.Detail);
                if (!over) lines.Add(Reason(d.Problem, (int)d.Threshold, L));
                path = "/monitors?tab=uptime" + project;
                break;
            case "cert":
                title = over ? L($"Certificate is renewed: {d.Rule}", $"Sertifika yenilendi: {d.Rule}", $"证书已更新：{d.Rule}", $"Certificat renouvelé : {d.Rule}") : d.Count < 0 ? L($"Certificate has expired: {d.Rule}", $"Sertifikanın süresi doldu: {d.Rule}", $"证书已过期：{d.Rule}", $"Certificat expiré : {d.Rule}") : L($"Certificate expires in {F(d.Count)} days: {d.Rule}", $"Sertifikanın bitmesine {F(d.Count)} gün var: {d.Rule}", $"证书将在 {F(d.Count)} 天后过期：{d.Rule}", $"Le certificat expire dans {F(d.Count)} jours : {d.Rule}");
                lines.Add(d.To is null ? d.Detail : $"{d.Detail} ({At(d.To)})");
                path = "/monitors?tab=uptime" + project;
                break;
            case "slo":
                title = over ? L($"Error budget is no longer burning: {d.Rule}", $"Hata bütçesi artık hızlı tükenmiyor: {d.Rule}", $"错误预算不再快速消耗：{d.Rule}", $"Le budget d’erreur ne s’épuise plus : {d.Rule}") : L($"Error budget is burning: {d.Rule}", $"Hata bütçesi hızla tükeniyor: {d.Rule}", $"错误预算正在快速消耗：{d.Rule}", $"Le budget d’erreur s’épuise vite : {d.Rule}");
                if (!over) lines.Add(L($"{where}: {F(d.Count)} times the sustainable rate over the last {d.Minutes / 60} h.", $"{where}: son {d.Minutes / 60} saatte sürdürülebilir hızın {F(d.Count)} katı.", $"{where}：最近 {d.Minutes / 60} 小时的消耗速度是可持续速度的 {F(d.Count)} 倍。", $"{where} : {F(d.Count)} fois le rythme soutenable sur les {d.Minutes / 60} dernières heures."));
                if (over && d.Agg == "gone") { /* kalan bütçe açılıştaki sayıdır, bugünü anlatmaz */ }
                else if (double.TryParse(d.Detail, CultureInfo.InvariantCulture, out var left) && left <= 0) lines.Add(L($"Target {F(d.Threshold)}%, the budget is used up.", $"Hedef %{F(d.Threshold)}, bütçe tükendi.", $"目标 {F(d.Threshold)}%，预算已用完。", $"Objectif {F(d.Threshold)} %, le budget est épuisé."));
                else lines.Add(L($"Target {F(d.Threshold)}%, {d.Detail}% of the budget is left.", $"Hedef %{F(d.Threshold)}, bütçenin %{d.Detail} kadarı kaldı.", $"目标 {F(d.Threshold)}%，预算剩余 {d.Detail}%。", $"Objectif {F(d.Threshold)} %, il reste {d.Detail} % du budget."));
                path = "/monitors?tab=slos" + project;
                break;
            default: // anomaly
                title = over ? L($"Back to normal: {d.Rule}", $"Normale döndü: {d.Rule}", $"已恢复正常：{d.Rule}", $"Retour à la normale : {d.Rule}") : L($"Unusual: {d.Rule}", $"Olağan dışı: {d.Rule}", $"异常：{d.Rule}", $"Inhabituel : {d.Rule}");
                var unit = d.Unit == "ms" ? " ms" : "";
                lines.Add(L($"{F(d.Count)}{unit} in the last {d.Minutes} minutes, usually {F(d.Threshold)}{unit} at this time.", $"Son {d.Minutes} dakikada {F(d.Count)}{unit}, bu saatlerde genelde {F(d.Threshold)}{unit}.", $"最近 {d.Minutes} 分钟为 {F(d.Count)}{unit}，此时段通常为 {F(d.Threshold)}{unit}。", $"{F(d.Count)}{unit} sur {d.Minutes} minutes, habituellement {F(d.Threshold)}{unit} à cette heure."));
                if (d.Query.Length > 0) lines.Add(L("Search: ", "Arama: ", "搜索：", "Recherche : ") + d.Query);
                path = "/alerts?" + project.TrimStart('&');
                break;
        }

        if (over && d.Agg == "gone") title = L($"No longer watched: {d.Rule}", $"Artık izlenmiyor: {d.Rule}", $"不再监控：{d.Rule}", $"N’est plus surveillé : {d.Rule}");
        return (title, lines, path);
    }

    private static string Reason(string error, int code, Func<string, string, string, string, string> L)
    {
        var i = error.IndexOf(": ", StringComparison.Ordinal);
        var (kind, more) = i < 0 ? (error, "") : (error[..i], error[(i + 2)..]);
        return kind switch
        {
            "timeout" => L("No answer in time", "Zamanında yanıt gelmedi", "未在规定时间内响应", "Pas de réponse à temps"),
            "status" => L($"Unexpected status code {code}", $"Beklenmeyen durum kodu {code}", $"意外的状态码 {code}", $"Code de statut inattendu {code}"),
            "text_missing" => L("The expected text is not in the answer", "Beklenen metin yanıtta yok", "响应中没有预期的文本", "Le texte attendu est absent de la réponse"),
            "dns" => L("The name could not be resolved", "Ad çözülemedi", "无法解析域名", "Le nom n’a pas pu être résolu"),
            "refused" => L("The connection was refused", "Bağlantı reddedildi", "连接被拒绝", "La connexion a été refusée"),
            "unreachable" => L("The network cannot be reached", "Ağa ulaşılamıyor", "网络不可达", "Le réseau est injoignable"),
            "tls" => L("The certificate is not accepted", "Sertifika kabul edilmedi", "证书不被接受", "Le certificat n’est pas accepté"),
            "ping_forbidden" => L("This server may not send pings", "Bu sunucunun ping atma izni yok", "此服务器无权发送 ping", "Ce serveur n’a pas le droit d’envoyer de ping"),
            "dns_missing" => L("The name does not exist", "Böyle bir ad yok", "该域名不存在", "Ce nom n’existe pas"),
            "dns_empty" => L("There is no record of this type", "Bu türde kayıt yok", "没有该类型的记录", "Aucun enregistrement de ce type"),
            "dns_failed" => L("The DNS server returned an error", "DNS sunucusu hata döndürdü", "DNS 服务器返回错误", "Le serveur DNS a renvoyé une erreur"),
            "value_differs" => L("The record has another value", "Kaydın değeri farklı", "记录的值不同", "L’enregistrement a une autre valeur"),
            "json_invalid" => L("The answer is not valid JSON", "Yanıt geçerli JSON değil", "响应不是有效的 JSON", "La réponse n’est pas un JSON valide"),
            "json_missing" => L("The JSON value was not found", "JSON değeri bulunamadı", "未找到 JSON 值", "La valeur JSON est introuvable"),
            "json_differs" => L("The JSON value is not the expected one", "JSON değeri beklenenden farklı", "JSON 值与预期不符", "La valeur JSON n’est pas celle attendue"),
            "protocol" => L("Something else answers on this port", "Bu kapıda beklenen türde bir sunucu yok", "该端口上的服务类型不符", "Ce port répond, mais pas avec le protocole attendu"),
            "not_ready" => L("The server answers but is not ready", "Sunucu yanıt veriyor ama hazır değil", "服务器有响应但尚未就绪", "Le serveur répond mais n’est pas prêt"),
            "too_many_redirects" => L("Too many redirects", "Çok fazla yönlendirme", "重定向次数过多", "Trop de redirections"),
            "redirect_refused" => L("It redirects to an address that is not followed", "İzlenmeyen bir adrese yönlendiriyor", "重定向到了不允许的地址", "Elle redirige vers une adresse non suivie"),
            "address_not_allowed" => L("This address is not allowed", "Bu adrese izin verilmiyor", "不允许访问该地址", "Cette adresse n’est pas autorisée"),
            _ => L("The connection failed", "Bağlantı kurulamadı", "连接失败", "La connexion a échoué"),
        } + (more.Length > 0 ? ": " + more : "");
    }
}
