namespace Ostrich.Core;

/// <summary>The data type of a tag, which decides the value column it is stored in.</summary>
public enum TagDataType
{
    Double,
    Long,
    Bool,
    String,
}

/// <summary>
/// One raw historian value, matching a row of ostrich.tag_value.
/// Exactly one of <see cref="Double"/>, <see cref="Long"/> or <see cref="Bool"/> is set
/// for a good value; all may be null for a bad-quality value with no reading.
/// </summary>
public readonly record struct TagValue(
    int TagId,
    DateTimeOffset Timestamp,
    double? Double,
    long? Long,
    bool? Bool,
    StatusCode Quality,
    DateTimeOffset? ServerTimestamp = null)
{
    public static TagValue FromDouble(int tagId, DateTimeOffset ts, double value, StatusCode quality = default) =>
        new(tagId, ts, value, null, null, quality);

    public static TagValue FromLong(int tagId, DateTimeOffset ts, long value, StatusCode quality = default) =>
        new(tagId, ts, null, value, null, quality);

    public static TagValue FromBool(int tagId, DateTimeOffset ts, bool value, StatusCode quality = default) =>
        new(tagId, ts, null, null, value, quality);
}
