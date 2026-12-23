using System.Globalization;
using System.Text;
using System.Text.Json;
using static LogServer.Ai.IncidentPacketBuilder;
using static LogServer.Query.LogQueries;

namespace LogServer.Ai;

/// <summary>Bir isteğin adımlarını girintili metne çevirir. Yer dar olduğunda hatalı ve uzun süren adımlar, ataları ile birlikte kalır.</summary>
public static class SpanTree
{
    public static string Text(List<JsonElement> spans, int limit)
    {
        if (spans.Count == 0) return "";
        var byId = spans.GroupBy(s => Str(s, "span_id")).ToDictionary(g => g.Key, g => g.First());
        var children = spans.ToLookup(s => byId.ContainsKey(Str(s, "parent_id")) && Str(s, "parent_id") != Str(s, "span_id") ? Str(s, "parent_id") : "");
        var keep = new HashSet<string>();
        foreach (var s in spans.OrderByDescending(s => Str(s, "status") == "error").ThenByDescending(s => Num(s, "duration_ms")))
        {
            var path = new List<string>();
            for (var x = s; path.Count < 100; x = byId[Str(x, "parent_id")]) { path.Add(Str(x, "span_id")); if (!byId.ContainsKey(Str(x, "parent_id")) || path.Contains(Str(x, "parent_id"))) break; }
            var add = path.Where(p => !keep.Contains(p)).ToList();
            if (keep.Count + add.Count > limit) continue;
            keep.UnionWith(add);
        }

        var start = spans.Min(s => Time(s, "ts"));
        var b = new StringBuilder("Steps (+start ms, duration ms, service, name):");
        void Walk(string parent, int depth)
        {
            foreach (var s in children[parent].OrderBy(s => Time(s, "ts")))
            {
                if (!keep.Contains(Str(s, "span_id"))) continue;
                b.Append('\n').Append(' ', Math.Min(depth, 12) * 2).Append(CultureInfo.InvariantCulture, $"+{(Time(s, "ts") - start).TotalMilliseconds:0} {Num(s, "duration_ms"):0.#}ms {Svc(s)} {One(Str(s, "name"), 120)}");
                if (Str(s, "status") == "error") b.Append(" ERROR").Append(Str(s, "status_message") is { Length: > 0 } m ? " " + One(m, 160) : "");
                if (depth < 100) Walk(Str(s, "span_id"), depth + 1);
            }
        }

        Walk("", 0);
        if (keep.Count < byId.Count) b.Append(CultureInfo.InvariantCulture, $"\n({byId.Count - keep.Count} shorter steps left out)");
        return b.ToString();
    }
}
