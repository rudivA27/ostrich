using System.Text.Json;

namespace Ostrich.Server.Data;

/// <summary>Summarises an audit row as "field: old → new" lines.</summary>
public static class AuditDiff
{
    private static readonly HashSet<string> Ignore = ["created_at", "updated_at", "last_login_at"];

    public static IEnumerable<(string Key, string Change)> Changes(string? oldJson, string? newJson)
    {
        var o = Parse(oldJson);
        var n = Parse(newJson);
        foreach (var key in o.Keys.Union(n.Keys).Where(k => !Ignore.Contains(k)))
        {
            o.TryGetValue(key, out var ov);
            n.TryGetValue(key, out var nv);
            if (ov == nv) continue;
            if (oldJson is null) { if (nv is not null and not "null") yield return (key, nv); }
            else if (newJson is null) { if (ov is not null and not "null") yield return (key, ov); }
            else yield return (key, $"{ov ?? "–"} → {nv ?? "–"}");
        }
    }

    private static Dictionary<string, string?> Parse(string? json)
    {
        if (json is null) return [];
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind switch
        {
            JsonValueKind.String => p.Value.GetString(),
            JsonValueKind.Null => null,
            _ => p.Value.GetRawText(),
        });
    }
}
