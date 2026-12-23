using System.Globalization;
using LogServer.Access;
using LogServer.Alerts;

namespace LogServer.Hosts;

/// <summary>Makine uyarılarının kanallara giden metni ve olay paketindeki tek satırlık durum.</summary>
public static class HostText
{
    public static (string Title, List<string> Lines, string Path) Of(Notice n, string language)
    {
        var d = n.Data;
        string L(string en, string tr, string zh, string fr) => language switch { "tr" => tr, "zh" => zh, "fr" => fr, _ => en };
        static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        var (over, h) = (n.Status == "resolved", d.Host);
        var title = (d.Metric, over) switch
        {
            (_, true) when d.Agg == "gone" => L($"No longer watched: {Name(d)}", $"Artık izlenmiyor: {Name(d)}", $"不再监控：{Name(d)}", $"N'est plus surveillé : {Name(d)}"),
            ("down", false) => L($"Server is down: {h}", $"Sunucu kapalı: {h}", $"服务器离线：{h}", $"Serveur injoignable : {h}"),
            ("down", true) => L($"Server is up again: {h}", $"Sunucu yeniden açık: {h}", $"服务器已恢复在线：{h}", $"Serveur de nouveau en ligne : {h}"),
            ("disk", false) => L($"Disk is {F(d.Count)}% full: {h}", $"Disk %{F(d.Count)} dolu: {h}", $"磁盘已使用 {F(d.Count)}%：{h}", $"Disque plein à {F(d.Count)} % : {h}"),
            ("disk", true) => L($"Disk has space again: {h}", $"Diskte yeniden yer var: {h}", $"磁盘空间已恢复：{h}", $"Le disque a de nouveau de la place : {h}"),
            ("memory", false) => L($"Memory is {F(d.Count)}% full: {h}", $"Bellek %{F(d.Count)} dolu: {h}", $"内存已使用 {F(d.Count)}%：{h}", $"Mémoire utilisée à {F(d.Count)} % : {h}"),
            ("memory", true) => L($"Memory is back to normal: {h}", $"Bellek normale döndü: {h}", $"内存已恢复正常：{h}", $"Mémoire revenue à la normale : {h}"),
            ("cpu", false) => L($"CPU is at {F(d.Count)}%: {h}", $"İşlemci %{F(d.Count)}: {h}", $"CPU 使用率 {F(d.Count)}%：{h}", $"Processeur à {F(d.Count)} % : {h}"),
            ("cpu", true) => L($"CPU is back to normal: {h}", $"İşlemci normale döndü: {h}", $"CPU 已恢复正常：{h}", $"Processeur revenu à la normale : {h}"),
            (_, true) => L($"Container is running again: {d.Detail}", $"Kapsayıcı yeniden çalışıyor: {d.Detail}", $"容器已恢复运行：{d.Detail}", $"Le conteneur fonctionne à nouveau : {d.Detail}"),
            _ => d.Agg == "restarting" ? L($"Container keeps restarting: {d.Detail}", $"Kapsayıcı yeniden başlıyor: {d.Detail}", $"容器正在重启：{d.Detail}", $"Le conteneur redémarre : {d.Detail}") : L($"Container stopped: {d.Detail}", $"Kapsayıcı durdu: {d.Detail}", $"容器已停止：{d.Detail}", $"Conteneur arrêté : {d.Detail}"),
        };
        var lines = new List<string>();
        if (d.Metric == "container") lines.Add(L("Server: ", "Sunucu: ", "服务器：", "Serveur : ") + h);
        if (!over)
        {
            if (d.Metric == "down") lines.Add(L($"Last heard from it at {d.Detail}.", $"Son haber: {d.Detail}.", $"最近一次上报：{d.Detail}。", $"Dernier signal : {d.Detail}."));
            if (d.Metric == "disk") lines.Add($"{d.Detail} · " + L($"limit {F(d.Threshold)}%", $"sınır %{F(d.Threshold)}", $"阈值 {F(d.Threshold)}%", $"seuil {F(d.Threshold)} %"));
            if (d.Metric is "memory" or "cpu") lines.Add(L($"Average of the last {d.Minutes} minutes, limit {F(d.Threshold)}%", $"Son {d.Minutes} dakikanın ortalaması, sınır %{F(d.Threshold)}", $"最近 {d.Minutes} 分钟的平均值，阈值 {F(d.Threshold)}%", $"Moyenne des {d.Minutes} dernières minutes, seuil {F(d.Threshold)} %"));
        }

        lines.Add(L("Alert: ", "Uyarı: ", "告警：", "Alerte : ") + d.Rule);
        return (title, lines, Path(d));
    }

    private static string Name(NoticeData d) => d.Metric == "container" ? d.Detail : d.Host;
    public static string Path(NoticeData d) => $"/hosts/{Uri.EscapeDataString(d.Host)}?project={Uri.EscapeDataString(Project.Shown(d.Project))}" + (d.Metric == "container" ? "&container=" + Uri.EscapeDataString(d.Detail) : "");

    /// <summary>"web-1: disk / 97% full since 14:02" gibi tek satır. Yapay zekâya ve MCP'ye gittiği için İngilizcedir.</summary>
    public static string Line(HostState s) => $"{s.Host}: " + string.Join(", ", s.Items.Select(i => (i.Kind switch
    {
        "disk" => $"disk {i.Item} {i.Value:0%} full",
        "memory" => $"memory {i.Value:0%} used",
        "cpu" => $"CPU at {i.Value:0%}",
        "container_memory" => $"container {i.Item} at {i.Value:0%} of its memory limit",
        "container_restarted" => $"container {i.Item} restarted",
        _ => $"container {i.Item} stopped",
    }) + $" {(i.Kind.StartsWith("container_r", StringComparison.Ordinal) || i.Kind == "container_stopped" ? "at" : "since")} {i.At:HH:mm} UTC"));
}
