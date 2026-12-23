namespace LogServer.Status;

/// <summary>Durum sayfasının, rozetin, beslemenin ve abonelik iletilerinin metinleri.</summary>
public sealed record StatusText(string Code, IReadOnlyDictionary<string, string> Overall, IReadOnlyDictionary<string, string> Part, IReadOnlyDictionary<string, string> State, IReadOnlyDictionary<string, string> T)
{
    public string this[string k] => T[k];
    private static Dictionary<string, string> D(params string[] v) => Enumerable.Range(0, v.Length / 2).ToDictionary(i => v[i * 2], i => v[i * 2 + 1]);

    public static readonly StatusText[] All =
    [
        new("en",
            D("ok", "Everything is working", "degraded", "Some services have problems", "partial", "Some services are down", "down", "All services are down", "maintenance", "Maintenance in progress", "unknown", "No current data"),
            D("ok", "Working", "degraded", "Problems", "down", "Down", "maintenance", "Maintenance", "unknown", "No data", "none", "No data", "partial", "Partly down"),
            D("investigating", "Investigating", "identified", "Cause found", "monitoring", "Watching the fix", "resolved", "Resolved", "planned", "Planned", "running", "In progress", "done", "Completed", "", "Note"),
            D("now", "Current incidents", "planned", "Planned maintenance", "past", "Past incidents", "noPast", "No incidents in the last {n} days.", "updated", "Updated", "old", "The state could not be refreshed. This is how it was at", "days", "{n} days ago", "today", "Today", "uptime", "{p}% available in {n} days", "dayUp", "{p}% available", "affects", "Affects", "from", "From", "to", "to", "feed", "Atom feed",
              "subTitle", "Get updates by e-mail", "email", "E-mail address", "subscribe", "Subscribe", "subText", "You get a message when an incident or maintenance is announced or updated. You can leave with one click.", "subSent", "Check your inbox. If the address is correct, a message with a confirmation link is on its way.", "subBad", "This is not a valid e-mail address.", "slow", "Too many attempts. Please try again later.",
              "locked", "This page is protected", "password", "Password", "open", "Open", "wrong", "The password is not correct.", "gone", "This page does not exist", "goneText", "Check the address.", "down", "The status cannot be shown right now", "downText", "Please try again in a minute.",
              "confirmTitle", "Confirm your subscription", "confirmText", "Updates will be sent to this address.", "confirm", "Confirm", "confirmed", "You are subscribed.", "leaveTitle", "Stop the e-mails?", "leaveText", "You will not get updates from this page any more.", "leave", "Unsubscribe", "left", "You are unsubscribed.", "linkBad", "This link has expired or is not valid.", "back", "To the status page",
              "mailConfirm", "Confirm your subscription", "mailConfirmText", "Someone, probably you, asked for status updates to this address. Open the link to confirm. If it was not you, ignore this message; nothing more will be sent.", "mailLeave", "Unsubscribe", "mailOpen", "Open the status page",
              "autoTitle", "{name} is not available", "autoText", "Our monitoring noticed that {name} is not responding. We are looking into it.", "autoDone", "{name} is responding again.")),
        new("tr",
            D("ok", "Her şey çalışıyor", "degraded", "Bazı servislerde sorun var", "partial", "Bazı servisler çalışmıyor", "down", "Hiçbir servis çalışmıyor", "maintenance", "Bakım sürüyor", "unknown", "Güncel veri yok"),
            D("ok", "Çalışıyor", "degraded", "Sorunlu", "down", "Çalışmıyor", "maintenance", "Bakımda", "unknown", "Veri yok", "none", "Veri yok", "partial", "Kısmen çalışmıyor"),
            D("investigating", "İnceleniyor", "identified", "Nedeni bulundu", "monitoring", "Düzeltme izleniyor", "resolved", "Çözüldü", "planned", "Planlandı", "running", "Sürüyor", "done", "Tamamlandı", "", "Not"),
            D("now", "Süren olaylar", "planned", "Planlı bakım", "past", "Geçmiş olaylar", "noPast", "Son {n} günde olay yok.", "updated", "Güncellendi", "old", "Durum yenilenemedi. Son bilinen hali:", "days", "{n} gün önce", "today", "Bugün", "uptime", "{n} günde %{p} erişilebilir", "dayUp", "%{p} erişilebilir", "affects", "Etkilenen", "from", "Başlangıç", "to", "bitiş", "feed", "Atom beslemesi",
              "subTitle", "Gelişmeleri e-postayla al", "email", "E-posta adresi", "subscribe", "Abone ol", "subText", "Bir olay ya da bakım duyurulduğunda veya güncellendiğinde ileti alırsın. Tek tıkla ayrılabilirsin.", "subSent", "Gelen kutuna bak. Adres doğruysa onay bağlantısı olan bir ileti yolda.", "subBad", "Bu geçerli bir e-posta adresi değil.", "slow", "Çok fazla deneme yapıldı. Lütfen sonra yeniden dene.",
              "locked", "Bu sayfa korumalı", "password", "Parola", "open", "Aç", "wrong", "Parola doğru değil.", "gone", "Böyle bir sayfa yok", "goneText", "Adresi kontrol et.", "down", "Durum şu anda gösterilemiyor", "downText", "Lütfen bir dakika sonra yeniden dene.",
              "confirmTitle", "Aboneliğini onayla", "confirmText", "Gelişmeler bu adrese gönderilecek.", "confirm", "Onayla", "confirmed", "Abone oldun.", "leaveTitle", "E-postalar dursun mu?", "leaveText", "Bu sayfadan artık ileti almayacaksın.", "leave", "Abonelikten çık", "left", "Abonelikten çıktın.", "linkBad", "Bu bağlantının süresi dolmuş ya da bağlantı geçersiz.", "back", "Durum sayfasına git",
              "mailConfirm", "Aboneliğini onayla", "mailConfirmText", "Birisi, büyük olasılıkla sen, durum gelişmelerinin bu adrese gönderilmesini istedi. Onaylamak için bağlantıyı aç. Sen değilsen bu iletiyi yok say; başka bir şey gönderilmez.", "mailLeave", "Abonelikten çık", "mailOpen", "Durum sayfasını aç",
              "autoTitle", "{name} kullanılamıyor", "autoText", "İzleme sistemimiz {name} için yanıt alamadı. İnceliyoruz.", "autoDone", "{name} yeniden yanıt veriyor.")),
        new("zh",
            D("ok", "一切正常", "degraded", "部分服务出现问题", "partial", "部分服务不可用", "down", "所有服务均不可用", "maintenance", "正在维护", "unknown", "暂无最新数据"),
            D("ok", "正常", "degraded", "有问题", "down", "不可用", "maintenance", "维护中", "unknown", "无数据", "none", "无数据", "partial", "部分不可用"),
            D("investigating", "调查中", "identified", "已找到原因", "monitoring", "正在观察修复效果", "resolved", "已解决", "planned", "已计划", "running", "进行中", "done", "已完成", "", "说明"),
            D("now", "当前事件", "planned", "计划维护", "past", "历史事件", "noPast", "最近 {n} 天没有事件。", "updated", "更新于", "old", "暂时无法刷新状态。以下为该时间的状态：", "days", "{n} 天前", "today", "今天", "uptime", "{n} 天内可用率 {p}%", "dayUp", "可用率 {p}%", "affects", "受影响", "from", "从", "to", "至", "feed", "Atom 订阅源",
              "subTitle", "通过电子邮件接收更新", "email", "电子邮箱", "subscribe", "订阅", "subText", "发布或更新事件和维护时，您会收到邮件。可一键退订。", "subSent", "请查看收件箱。如果地址正确，您将收到一封带有确认链接的邮件。", "subBad", "电子邮箱地址无效。", "slow", "尝试次数过多，请稍后再试。",
              "locked", "此页面受保护", "password", "密码", "open", "打开", "wrong", "密码不正确。", "gone", "页面不存在", "goneText", "请检查地址。", "down", "暂时无法显示状态", "downText", "请一分钟后重试。",
              "confirmTitle", "确认订阅", "confirmText", "更新将发送到此地址。", "confirm", "确认", "confirmed", "订阅成功。", "leaveTitle", "停止接收邮件？", "leaveText", "您将不再收到此页面的更新。", "leave", "退订", "left", "您已退订。", "linkBad", "链接已过期或无效。", "back", "前往状态页面",
              "mailConfirm", "确认订阅", "mailConfirmText", "有人（可能是您）请求将状态更新发送到此地址。打开链接即可确认。如果不是您本人操作，请忽略此邮件，我们不会再发送任何内容。", "mailLeave", "退订", "mailOpen", "打开状态页面",
              "autoTitle", "{name} 不可用", "autoText", "我们的监控发现 {name} 没有响应，正在调查。", "autoDone", "{name} 已恢复响应。")),
        new("fr",
            D("ok", "Tout fonctionne", "degraded", "Certains services ont des problèmes", "partial", "Certains services sont en panne", "down", "Tous les services sont en panne", "maintenance", "Maintenance en cours", "unknown", "Aucune donnée récente"),
            D("ok", "Fonctionne", "degraded", "Problèmes", "down", "En panne", "maintenance", "Maintenance", "unknown", "Aucune donnée", "none", "Aucune donnée", "partial", "En partie en panne"),
            D("investigating", "En cours d’analyse", "identified", "Cause trouvée", "monitoring", "Correctif sous surveillance", "resolved", "Résolu", "planned", "Prévue", "running", "En cours", "done", "Terminée", "", "Note"),
            D("now", "Incidents en cours", "planned", "Maintenance prévue", "past", "Incidents passés", "noPast", "Aucun incident ces {n} derniers jours.", "updated", "Mis à jour", "old", "L’état n’a pas pu être actualisé. Voici la situation au", "days", "Il y a {n} jours", "today", "Aujourd’hui", "uptime", "Disponible à {p} % sur {n} jours", "dayUp", "Disponible à {p} %", "affects", "Services concernés", "from", "Du", "to", "au", "feed", "Flux Atom",
              "subTitle", "Recevoir les nouvelles par e-mail", "email", "Adresse e-mail", "subscribe", "S’abonner", "subText", "Vous recevez un message quand un incident ou une maintenance est annoncé ou mis à jour. Vous pouvez vous désabonner en un clic.", "subSent", "Consultez votre boîte de réception. Si l’adresse est correcte, un message avec un lien de confirmation est en route.", "subBad", "Cette adresse e-mail n’est pas valide.", "slow", "Trop de tentatives. Réessayez plus tard.",
              "locked", "Cette page est protégée", "password", "Mot de passe", "open", "Ouvrir", "wrong", "Le mot de passe est incorrect.", "gone", "Cette page n’existe pas", "goneText", "Vérifiez l’adresse.", "down", "L’état ne peut pas être affiché pour le moment", "downText", "Réessayez dans une minute.",
              "confirmTitle", "Confirmez votre abonnement", "confirmText", "Les nouvelles seront envoyées à cette adresse.", "confirm", "Confirmer", "confirmed", "Vous êtes abonné.", "leaveTitle", "Arrêter les e-mails ?", "leaveText", "Vous ne recevrez plus de nouvelles de cette page.", "leave", "Se désabonner", "left", "Vous êtes désabonné.", "linkBad", "Ce lien a expiré ou n’est pas valide.", "back", "Vers la page d’état",
              "mailConfirm", "Confirmez votre abonnement", "mailConfirmText", "Quelqu’un, sans doute vous, a demandé à recevoir les nouvelles de cette page d’état à cette adresse. Ouvrez le lien pour confirmer. Si ce n’était pas vous, ignorez ce message ; rien d’autre ne sera envoyé.", "mailLeave", "Se désabonner", "mailOpen", "Ouvrir la page d’état",
              "autoTitle", "{name} est indisponible", "autoText", "Notre surveillance a constaté que {name} ne répond pas. Nous examinons le problème.", "autoDone", "{name} répond de nouveau.")),
    ];

    public static StatusText Of(string code) => All.FirstOrDefault(x => x.Code == code) ?? All[0];
    public static StatusText For(string accept) => accept.Split(',', 12).Select(x => x.Trim()).Select(x => All.FirstOrDefault(o => x.StartsWith(o.Code, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(x => x is not null) ?? All[0];
    public string F(string k, string name, object v) => T[k].Replace("{" + name + "}", v.ToString());
}
