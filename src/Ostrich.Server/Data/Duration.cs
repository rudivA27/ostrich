using System.Globalization;
using System.Text.RegularExpressions;

namespace Ostrich.Server.Data;

/// <summary>Parses and formats durations such as "10 min", "1 h", "30 s" or "01:00:00".</summary>
public static partial class Duration
{
    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*(ms|s|sec|secs|second|seconds|m|min|mins|minute|minutes|h|hr|hrs|hour|hours|d|day|days)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UnitPattern();

    public static bool TryParse(string? text, out TimeSpan? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var m = UnitPattern().Match(text);
        if (m.Success)
        {
            var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            value = m.Groups[2].Value.ToLowerInvariant() switch
            {
                "ms" => TimeSpan.FromMilliseconds(n),
                var u when u.StartsWith('s') => TimeSpan.FromSeconds(n),
                var u when u.StartsWith('m') => TimeSpan.FromMinutes(n),
                var u when u.StartsWith('h') => TimeSpan.FromHours(n),
                _ => TimeSpan.FromDays(n),
            };
            return true;
        }
        if (TimeSpan.TryParse(text.Trim(), CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero)
        {
            value = ts;
            return true;
        }
        return false;
    }

    public static TimeSpan? Parse(string? text, string field) =>
        TryParse(text, out var v) ? v : throw new ValidationException($"{field}: '{text}' is not a duration. Use for example 30 s, 10 min, 1 h or 01:00:00.");

    public static string Format(TimeSpan? value)
    {
        if (value is not { } t) return "";
        if (t == TimeSpan.Zero) return "0 s";
        if (t.TotalDays >= 1 && t.TotalDays % 1 == 0) return $"{t.TotalDays:0} d";
        if (t.TotalHours >= 1 && t.TotalHours % 1 == 0) return $"{t.TotalHours:0} h";
        if (t.TotalMinutes >= 1 && t.TotalMinutes % 1 == 0) return $"{t.TotalMinutes:0} min";
        if (t.TotalSeconds % 1 == 0) return $"{t.TotalSeconds:0} s";
        return $"{t.TotalMilliseconds:0} ms";
    }
}
