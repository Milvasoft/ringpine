using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace LogServer.Status;

/// <summary>Dışarıya giden her şeyin çizimi. Yalnızca <see cref="View"/> alır; sayfada gösterilmemesi gereken bir bilgi buraya hiç gelmez.</summary>
public static class StatusHtml
{
    private const string Style = """
        :root{color-scheme:light;--bg:#f4f4f4;--card:#fff;--fill:#0000000d;--line:#00000012;--text:#171717;--soft:#5c5c5c;--ok:#12805c;--warn:#c98a12;--bad:#c93a36;--calm:#3b7dc4;--none:#d4d4d4;--accent:#12805c;--ink:#fff}
        @media(prefers-color-scheme:dark){:root:not([data-theme=light]){color-scheme:dark;--bg:#0c0c0c;--card:#171717;--fill:#ffffff12;--line:#ffffff14;--text:#ededed;--soft:#a6a6a6;--ok:#3fae86;--warn:#d9a23a;--bad:#e8605b;--calm:#5b9be0;--none:#3a3a3a;--accent:#3fc495;--ink:#08170f}}
        :root[data-theme=dark]{color-scheme:dark;--bg:#0c0c0c;--card:#171717;--fill:#ffffff12;--line:#ffffff14;--text:#ededed;--soft:#a6a6a6;--ok:#3fae86;--warn:#d9a23a;--bad:#e8605b;--calm:#5b9be0;--none:#3a3a3a;--accent:#3fc495;--ink:#08170f}
        *{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:15px/1.5 "Segoe UI Variable Text","Segoe UI",system-ui,Roboto,sans-serif;font-variant-numeric:tabular-nums}
        main{max-width:1400px;margin:auto;padding:clamp(18px,3.4vw,48px);display:grid;gap:clamp(20px,2.4vw,32px)}main>*,#live>*{min-width:0}#live{display:grid;gap:clamp(20px,2.4vw,32px)}
        h1,h2,h3,p{margin:0;overflow-wrap:anywhere}h1{font-size:clamp(28px,4.6vw,46px);line-height:1.12;font-weight:640;letter-spacing:-.02em;text-wrap:balance}h2{font-size:18px;line-height:1.3;font-weight:620}h3{font-size:16px;line-height:1.4;font-weight:620}.soft{color:var(--soft)}
        .top{display:flex;align-items:center;gap:14px}.top img{height:36px;max-width:200px;object-fit:contain}.top b{font-size:17px;font-weight:620;overflow-wrap:anywhere}.now{display:grid;gap:10px;padding:clamp(6px,1.6vw,20px) 0}.now h1{display:flex;gap:.45em;align-items:baseline}
        .dot{flex:none;width:.52em;height:.52em;border-radius:50%;background:var(--none)}.dot.ok{background:var(--ok)}.dot.degraded{background:var(--warn)}.dot.down,.dot.partial{background:var(--bad)}.dot.maintenance{background:var(--calm)}
        .groups{display:grid;gap:16px;grid-template-columns:repeat(auto-fit,minmax(min(100%,460px),1fr));align-items:start}section{display:grid;gap:12px;align-content:start}.card{background:var(--card);border-radius:14px;padding:6px 20px}.part{padding:16px 0;display:grid;gap:8px}.part+.part,.inc+.inc{box-shadow:0 -1px var(--line)}
        .row{display:flex;gap:4px 16px;justify-content:space-between;align-items:baseline;flex-wrap:wrap}.is{display:inline-flex;gap:8px;align-items:baseline;white-space:nowrap}.is .dot{width:9px;height:9px}
        svg.bars{display:block;width:100%;height:32px}rect{fill:var(--none)}rect.ok{fill:var(--ok)}rect.degraded{fill:var(--warn)}rect.down{fill:var(--bad)}rect:hover{opacity:.65}.small{font-size:13px}
        .inc{padding:18px 0;display:grid;gap:10px}.tag{display:inline-block;padding:1px 9px;border-radius:6px;background:var(--fill);font-size:13px;font-weight:560;white-space:nowrap}ol{list-style:none;margin:0;padding:0;display:grid;gap:12px}li{display:grid;gap:2px}li p{max-width:78ch}
        .note{background:var(--card);border-radius:14px;padding:16px 20px}form{display:grid;gap:12px;max-width:560px}.line{display:flex;gap:8px;flex-wrap:wrap}label{font-weight:560}input{flex:1 1 220px;min-width:0;height:44px;padding:0 14px;border:0;border-radius:10px;background:var(--fill);color:inherit;font:inherit;font-size:16px}
        button{height:44px;padding:0 20px;border:0;border-radius:10px;background:var(--accent);color:var(--ink);font:inherit;font-weight:620;cursor:pointer}button:active{transform:scale(.97)}a{color:inherit;text-underline-offset:3px}:focus-visible{outline:2px solid var(--accent);outline-offset:2px}
        .err{color:var(--bad);font-weight:560}.trap{position:absolute;left:-9999px}footer{display:flex;flex-wrap:wrap;gap:8px 24px;font-size:14px}@media(max-width:560px){.card{padding:2px 16px}svg.bars{height:28px}}
        """;

    // Dakikada bir yalnızca durum bölümünü yeniler: yazılmakta olan form alanı silinmez
    private const string Script = """
        (()=>{const lang=document.documentElement.lang,live=()=>document.getElementById('live');
        const times=()=>document.querySelectorAll('time').forEach(t=>{const d=new Date(t.dateTime);if(isNaN(d))return;t.title=t.textContent;t.textContent=d.toLocaleString(lang,{day:'numeric',month:'short',year:d.getFullYear()===new Date().getFullYear()?undefined:'numeric',hour:'2-digit',minute:'2-digit'})});
        const day=e=>{const r=e.target.closest?.('rect[data-t]');if(r)r.closest('.part').querySelector('.day').textContent=r.dataset.t};
        document.addEventListener('pointerover',day);document.addEventListener('click',day);times();
        if(live())setInterval(async()=>{if(document.hidden)return;try{const r=await fetch(location.pathname);if(!r.ok)return;const d=new DOMParser().parseFromString(await r.text(),'text/html'),n=d.getElementById('live');if(n){live().replaceWith(document.adoptNode(n));document.title=d.title;times()}}catch{}},60000)})()
        """;

    private static string Sha(string s) => "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(s))) + "'";
    // Kaynak dosya CRLF ile derlenirse tarayıcı satır sonlarını LF okur ve özet tutmaz
    private static readonly string Css = Style.ReplaceLineEndings("\n"), Js = Script.ReplaceLineEndings("\n");
    public static readonly string Policy = $"default-src 'none'; style-src {Sha(Css)}; script-src {Sha(Js)}; img-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

    private static string E(string s) => WebUtility.HtmlEncode(s);
    private static string Text(string s) => E(s).Replace("\n", "<br>");
    private static string Iso(DateTime d) => d.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    private static string When(DateTime d) => $"<time datetime=\"{Iso(d)}\">{d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC</time>";
    private static string Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Num(double v, StatusText w) => w.Code is "tr" or "fr" ? Num(v).Replace('.', ',') : Num(v);

    /// <param name="root">Sayfanın yolu: "/status/ad"; kendi adında boş.</param>
    /// <param name="old">Durum bir süredir yenilenemiyor.</param>
    public static string Page(View v, StatusText w, string root, string theme, bool index, bool mail, bool old, bool feed = true)
    {
        var b = new StringBuilder();
        b.Append($"<header class=\"top\">{(v.Logo.Length > 0 ? $"<img src=\"{E(root)}/logo?v={v.Logo}\" alt=\"\">" : "")}<b>{E(v.Name)}</b></header><div id=\"live\"><div class=\"now\"><h1><span class=\"dot {v.State}\"></span>{E(w.Overall[v.State])}</h1>");
        if (v.Description.Length > 0) b.Append($"<p class=\"soft\">{Text(v.Description)}</p>");
        b.Append(old ? $"<p class=\"err\" role=\"status\">{E(w["old"])} {When(v.At)}</p></div>" : $"<p class=\"soft small\">{E(w["updated"])} {When(v.At)}</p></div>");
        void Incidents(string title, ViewIncident[] all) { if (all.Length == 0) return; b.Append($"<section><h2>{E(title)}</h2><div class=\"card\">"); foreach (var i in all) One(b, i, w); b.Append("</div></section>"); }
        Incidents(w["now"], v.Open);
        Incidents(w["planned"], v.Planned);
        if (v.Groups.Length > 0) b.Append("<div class=\"groups\">");
        foreach (var g in v.Groups)
        {
            b.Append($"<section>{(g.Name.Length > 0 ? $"<h2>{E(g.Name)}</h2>" : "")}<div class=\"card\">");
            foreach (var x in g.Parts)
            {
                var up = x.Uptime is { } u ? w.F("uptime", "p", Num(u, w)).Replace("{n}", v.Days.ToString()) : w.Part["none"];
                b.Append($"<div class=\"part\"><div class=\"row\"><h3>{E(x.Name)}</h3><span class=\"is\"><span class=\"dot {x.State}\"></span>{E(w.Part[x.State])}</span></div><svg class=\"bars\" viewBox=\"0 0 {x.Bars.Length * 4 - 1} 32\" preserveAspectRatio=\"none\" role=\"img\" aria-label=\"{E(x.Name)}: {E(up)}\">");
                for (var i = 0; i < x.Bars.Length; i++)
                {
                    var d = x.Bars[i];
                    b.Append($"<rect x=\"{i * 4}\" width=\"3\" height=\"32\" class=\"{d.Level}\" data-t=\"{d.Date:yyyy-MM-dd}: {E(w.Part[d.Level])}{(d.Uptime is { } p ? ", " + E(w.F("dayUp", "p", Num(p, w))) : "")}\"/>");
                }
                b.Append($"</svg><div class=\"row small soft\"><span>{E(w.F("days", "n", v.Days))}</span><span class=\"day\">{E(up)}</span><span>{E(w["today"])}</span></div></div>");
            }
            b.Append("</div></section>");
        }
        if (v.Groups.Length > 0) b.Append("</div>");
        if (v.Past.Length > 0) Incidents(w["past"], v.Past); else b.Append($"<section><h2>{E(w["past"])}</h2><p class=\"soft\">{E(w.F("noPast", "n", v.Days))}</p></section>");
        b.Append("</div>");
        if (mail) b.Append(Subscribe(w, root, ""));
        if (feed) b.Append($"<footer><a href=\"{E(root)}/feed.xml\">{E(w["feed"])}</a></footer>");
        return Shell(w, $"{v.Name}: {w.Overall[v.State]}", theme, index, b.ToString(), feed ? $"<link rel=\"alternate\" type=\"application/atom+xml\" title=\"{E(v.Name)}\" href=\"{E(root)}/feed.xml\">" : "");
    }

    private static void One(StringBuilder b, ViewIncident i, StatusText w)
    {
        b.Append($"<article class=\"inc\" id=\"i-{E(i.Id)}\"><div class=\"row\"><h3>{E(i.Title)}</h3><span class=\"tag\">{E(w.State[i.State])}</span></div><p class=\"soft small\">{(i.Maintenance ? $"{E(w["from"])} {When(i.From)} {E(w["to"])} {When(i.To!.Value)}" : When(i.From) + (i.To is { } t ? $" – {When(t)}" : ""))}{(i.Affected.Length > 0 ? $" · {E(w["affects"])}: {E(string.Join(", ", i.Affected))}" : "")}</p>");
        if (i.Updates.Length > 0) b.Append("<ol>").Append(string.Concat(i.Updates.Select(u => $"<li><span class=\"small soft\"><b>{E(w.State[u.State])}</b> · {When(u.At)}</span>{(u.Text.Length > 0 ? $"<p>{Text(u.Text)}</p>" : "")}</li>"))).Append("</ol>");
        b.Append("</article>");
    }

    // "website" alanını insan görmez; dolduran otomattır
    private static string Subscribe(StatusText w, string root, string error) => $"<section><h2>{E(w["subTitle"])}</h2><p class=\"soft\">{E(w["subText"])}</p><form method=\"post\" action=\"{E(root)}/subscribe\"><label for=\"email\">{E(w["email"])}</label><div class=\"line\"><input id=\"email\" name=\"email\" type=\"email\" autocomplete=\"email\" spellcheck=\"false\" maxlength=\"254\" required><button>{E(w["subscribe"])}</button></div>{(error.Length > 0 ? $"<p class=\"err\" role=\"alert\">{E(error)}</p>" : "")}<input class=\"trap\" name=\"website\" tabindex=\"-1\" autocomplete=\"off\" aria-hidden=\"true\"></form></section>";

    public static string SubscribeAgain(StatusText w, string root, string theme, string error) => Shell(w, w["subTitle"], theme, false, Subscribe(w, root, error) + Back(w, root));
    private static string Back(StatusText w, string root) => $"<p><a href=\"{E(root.Length > 0 ? root : "/")}\">{E(w["back"])}</a></p>";
    /// <summary>Tek cümlelik sayfa.</summary>
    public static string Say(StatusText w, string title, string text, string theme, string? back = null) => Shell(w, title, theme, false, $"<div class=\"now\"><h1>{E(title)}</h1>{(text.Length > 0 ? $"<p class=\"soft\">{E(text)}</p>" : "")}</div>{(back is null ? "" : Back(w, back))}");
    /// <summary>Onay düğmesi: posta kutusu tarayıcıları bağlantıyı kendiliğinden açar, o yüzden bağlantının açılması hiçbir şey yapmaz.</summary>
    public static string Ask(StatusText w, string title, string text, string button, string action, string token, string theme) => Shell(w, title, theme, false, $"<div class=\"now\"><h1>{E(title)}</h1><p class=\"soft\">{E(text)}</p></div><form method=\"post\" action=\"{E(action)}?t={E(token)}\"><div class=\"line\"><button>{E(button)}</button></div></form>");
    public static string Lock(StatusText w, string root, string theme, string error) => Shell(w, w["locked"], theme, false, $"<div class=\"now\"><h1>{E(w["locked"])}</h1></div><form method=\"post\" action=\"{E(root)}/password\"><label for=\"password\">{E(w["password"])}</label><div class=\"line\"><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"current-password\" maxlength=\"200\" required autofocus><button>{E(w["open"])}</button></div>{(error.Length > 0 ? $"<p class=\"err\" role=\"alert\">{E(error)}</p>" : "")}</form>");

    private static string Shell(StatusText w, string title, string theme, bool index, string body, string head = "") => $"<!doctype html><html lang=\"{(w.Code == "zh" ? "zh-Hans" : w.Code)}\"{(theme is "light" or "dark" ? $" data-theme=\"{theme}\"" : "")}><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">{(index ? "" : "<meta name=\"robots\" content=\"noindex,nofollow\">")}<title>{E(title)}</title>{head}<style>{Css}</style></head><body><main>{body}</main><script>{Js}</script></body></html>";

    // ---- makineler için

    private static readonly Dictionary<string, string> Colors = new() { ["ok"] = "#12805c", ["degraded"] = "#946200", ["partial"] = "#c0322f", ["down"] = "#c0322f", ["maintenance"] = "#2a66a8", ["unknown"] = "#6b6b6b" };

    public static string Badge(string label, string state, StatusText w)
    {
        static int Width(string s) => (int)Math.Ceiling(s.Sum(ch => ch > 0x2E7F ? 12 : ch is 'i' or 'l' or 'I' or '.' or ',' or ' ' or '\'' or 't' or 'f' or 'r' or 'j' ? 4.2 : ch is 'm' or 'w' or 'M' or 'W' ? 10.5 : char.IsUpper(ch) ? 8.2 : 6.7));
        // XML'de geçersiz karakterler bütün resmi bozar
        static string X(string s) => WebUtility.HtmlEncode(string.Concat(s.Where(ch => ch >= ' ' && ch is not ('\uFFFE' or '\uFFFF'))));
        if (label.Length > 60) label = label[..(char.IsHighSurrogate(label[59]) ? 59 : 60)] + "…";
        var text = w.Part[state];
        int a = Width(label) + 16, b = Width(text) + 16;
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{a + b}\" height=\"22\" role=\"img\" aria-label=\"{X(label)}: {X(text)}\"><title>{X(label)}: {X(text)}</title><clipPath id=\"c\"><rect width=\"{a + b}\" height=\"22\" rx=\"5\"/></clipPath><g clip-path=\"url(#c)\"><rect width=\"{a}\" height=\"22\" fill=\"#3c3c3c\"/><rect x=\"{a}\" width=\"{b}\" height=\"22\" fill=\"{Colors[state]}\"/></g><g fill=\"#fff\" text-anchor=\"middle\" font-family=\"Verdana,Geneva,DejaVu Sans,sans-serif\" font-size=\"11\"><text x=\"{(a / 2.0).ToString(CultureInfo.InvariantCulture)}\" y=\"15\" textLength=\"{a - 16}\" lengthAdjust=\"spacingAndGlyphs\">{X(label)}</text><text x=\"{(a + b / 2.0).ToString(CultureInfo.InvariantCulture)}\" y=\"15\" textLength=\"{b - 16}\" lengthAdjust=\"spacingAndGlyphs\">{X(text)}</text></g></svg>";
    }

    private static object Of(ViewIncident i) => new { id = i.Id, title = i.Title, state = i.State, from = Iso(i.From), to = i.To is { } t ? Iso(t) : null, affected = i.Affected, updates = i.Updates.Select(u => new { at = Iso(u.At), state = u.State, text = u.Text }) };
    private static object Of(ViewPart x, string group) => new { key = x.Key, name = x.Name, group, state = x.State, uptime = x.Uptime };
    public static string Data(View v) => JsonSerializer.Serialize(new { name = v.Name, state = v.State, updated = Iso(v.At), days = v.Days, components = v.Groups.SelectMany(g => g.Parts.Select(x => Of(x, g.Name))), incidents = v.Open.Where(i => !i.Maintenance).Select(Of), maintenance = v.Open.Where(i => i.Maintenance).Concat(v.Planned).Select(Of) });
    public static string Data(View v, string key) { var (g, x) = Find(v, key)!.Value; return JsonSerializer.Serialize(new { key = x.Key, name = x.Name, group = g.Name, state = x.State, uptime = x.Uptime, updated = Iso(v.At), days = x.Bars.Select(d => new { date = d.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), state = d.Level, uptime = d.Uptime }) }); }
    public static (ViewGroup Group, ViewPart Part)? Find(View v, string key) { foreach (var g in v.Groups) if (g.Parts.FirstOrDefault(x => x.Key == key) is { } x) return (g, x); return null; }

    /// <param name="address">Sayfanın tam adresi; bilinmiyorsa boş, o zaman bağlantı yazılmaz.</param>
    public static string Feed(View v, StatusText w, string address, string slug)
    {
        XNamespace a = "http://www.w3.org/2005/Atom";
        static string Id(string s) => "urn:uuid:" + new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("status " + s)).AsSpan(0, 16));
        static string Clean(string s) => string.Concat(s.Where(ch => ch is '\n' or '\t' || ch >= ' ' && ch is not ('\uFFFE' or '\uFFFF')));
        static DateTime Last(ViewIncident i) => i.Updates.Select(u => u.At).Append(i.To is { } t && !i.Maintenance ? t : DateTime.MinValue).Max() is var d && d == DateTime.MinValue ? i.From : d;
        var all = v.Open.Concat(v.Planned).Concat(v.Past).OrderByDescending(Last).Take(50).ToList();
        var feed = new XElement(a + "feed", new XAttribute(XNamespace.Xml + "lang", w.Code), new XElement(a + "id", Id(slug)), new XElement(a + "title", Clean(v.Name)), new XElement(a + "updated", Iso(all.Count > 0 ? Last(all[0]) : v.At)), new XElement(a + "author", new XElement(a + "name", Clean(v.Name))));
        if (address.Length > 0) feed.Add(new XElement(a + "link", new XAttribute("href", address)), new XElement(a + "link", new XAttribute("rel", "self"), new XAttribute("href", address + "/feed.xml")));
        foreach (var i in all)
        {
            var body = $"<p>{E(w.State[i.State])}{(i.Affected.Length > 0 ? $" · {E(w["affects"])}: {E(string.Join(", ", i.Affected))}" : "")}</p>" + (i.Maintenance ? $"<p>{E(w["from"])} {Iso(i.From)} {E(w["to"])} {Iso(i.To!.Value)}</p>" : "") + string.Concat(i.Updates.Select(u => $"<p><b>{E(w.State[u.State])}</b>, {Iso(u.At)}<br>{Text(u.Text)}</p>"));
            var e = new XElement(a + "entry", new XElement(a + "id", Id(slug + i.Id)), new XElement(a + "title", Clean(i.Title)), new XElement(a + "published", Iso(i.From < Last(i) ? i.From : Last(i))), new XElement(a + "updated", Iso(Last(i))), new XElement(a + "content", new XAttribute("type", "html"), Clean(body)));
            if (address.Length > 0) e.Add(new XElement(a + "link", new XAttribute("href", $"{address}#i-{i.Id}")));
            feed.Add(e);
        }
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + feed;
    }
}
