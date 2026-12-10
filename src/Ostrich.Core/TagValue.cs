namespace Ostrich.Core;

/// <summary>The data type of a tag, which decides the value column it is stored in.</summary>
public enum TagDataType
{
    Double,
    Long,
    Bool,
    String,
}

public static class TagDataTypes
{
    public static TagDataType Parse(string s) => s.ToLowerInvariant() switch
    {
        "double" => TagDataType.Double,
        "long" => TagDataType.Long,
        "bool" => TagDataType.Bool,
        "string" => TagDataType.String,
        _ => throw new ArgumentException($"Unknown data type '{s}'.", nameof(s)),
    };

    public static string ToDatabase(this TagDataType t) => t switch
    {
        TagDataType.Double => "double",
        TagDataType.Long => "long",
        TagDataType.Bool => "bool",
        _ => "string",
    };
}

/// <summary>
/// One raw historian value, matching a row of ostrich.tag_value (or ostrich.tag_value_text
/// when <see cref="Text"/> is used). At most one of the value fields is set; all may be
/// null for a bad-quality value with no reading.
/// </summary>
public readonly record struct TagValue(
    int TagId,
    DateTimeOffset Timestamp,
    double? Double,
    long? Long,
    bool? Bool,
    StatusCode Quality,
    DateTimeOffset? ServerTimestamp = null,
    string? Text = null)
{
    public static TagValue FromDouble(int tagId, DateTimeOffset ts, double value, StatusCode quality = default) =>
        new(tagId, ts, value, null, null, quality);

    public static TagValue FromLong(int tagId, DateTimeOffset ts, long value, StatusCode quality = default) =>
        new(tagId, ts, null, value, null, quality);

    public static TagValue FromBool(int tagId, DateTimeOffset ts, bool value, StatusCode quality = default) =>
        new(tagId, ts, null, null, value, quality);

    public static TagValue FromText(int tagId, DateTimeOffset ts, string? value, StatusCode quality = default) =>
        new(tagId, ts, null, null, null, quality, null, value);

    /// <summary>A "no value" marker, such as Bad_NoCommunication when a source disconnects.</summary>
    public static TagValue NoValue(int tagId, DateTimeOffset ts, StatusCode quality) =>
        new(tagId, ts, null, null, null, quality);

    /// <summary>True when the row belongs in ostrich.tag_value_text.</summary>
    public bool IsText => Text is not null;

    /// <summary>The value as a number (booleans as 0/1), or null when there is none.</summary>
    public double? Numeric => Double ?? (Long is { } l ? l : Bool is { } b ? (b ? 1.0 : 0.0) : null);

    public bool HasValue => Double is not null || Long is not null || Bool is not null || Text is not null;

    /// <summary>Same value and quality, ignoring timestamps.</summary>
    public bool SameValueAs(in TagValue other) =>
        Quality == other.Quality && Double.Equals(other.Double) && Long == other.Long && Bool == other.Bool &&
        string.Equals(Text, other.Text, StringComparison.Ordinal);

    public TagValue WithTimestamp(DateTimeOffset ts) => this with { Timestamp = ts, ServerTimestamp = null };
}
