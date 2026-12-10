using System.Globalization;
using Opc.Ua;
using Ostrich.Core;
using StatusCode = Ostrich.Core.StatusCode;

namespace Ostrich.Collector.OpcUa;

/// <summary>Turns OPC UA data values into historian values of the tag's data type.</summary>
public static class ValueConverter
{
    /// <summary>
    /// Converts a value. <paramref name="timestamp"/> is the time to store (normally the source
    /// timestamp). The OPC UA status code is kept as the quality; a value that cannot be converted
    /// is stored without a value and with Bad_TypeMismatch.
    /// </summary>
    public static TagValue Convert(int tagId, TagDataType type, DataValue dv, DateTimeOffset timestamp)
    {
        var quality = new StatusCode(dv.StatusCode.Code);
        DateTimeOffset? serverTs = dv.ServerTimestamp > DateTime.MinValue ? new DateTimeOffset(DateTime.SpecifyKind(dv.ServerTimestamp, DateTimeKind.Utc)) : null;
        var raw = dv.Value;
        if (raw is null) return TagValue.NoValue(tagId, timestamp, quality) with { ServerTimestamp = serverTs };

        try
        {
            TagValue v = type switch
            {
                TagDataType.Double => TagValue.FromDouble(tagId, timestamp, ToDouble(raw), quality),
                TagDataType.Long => TagValue.FromLong(tagId, timestamp, ToLong(raw), quality),
                TagDataType.Bool => TagValue.FromBool(tagId, timestamp, ToBool(raw), quality),
                _ => TagValue.FromText(tagId, timestamp, ToText(raw), quality),
            };
            return v with { ServerTimestamp = serverTs };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return TagValue.NoValue(tagId, timestamp, quality.IsBad ? quality : StatusCode.BadTypeMismatch) with { ServerTimestamp = serverTs };
        }
    }

    /// <summary>The time to store for a value: its source timestamp, else server timestamp, else now.</summary>
    public static DateTimeOffset SourceTime(DataValue dv, DateTimeOffset received)
    {
        if (dv.SourceTimestamp > DateTime.MinValue) return new DateTimeOffset(DateTime.SpecifyKind(dv.SourceTimestamp, DateTimeKind.Utc));
        if (dv.ServerTimestamp > DateTime.MinValue) return new DateTimeOffset(DateTime.SpecifyKind(dv.ServerTimestamp, DateTimeKind.Utc));
        return received;
    }

    private static double ToDouble(object v) => v switch
    {
        double d => d,
        float f => f,
        bool b => b ? 1 : 0,
        string s => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture),
        IConvertible c when v is not DateTime => c.ToDouble(CultureInfo.InvariantCulture),
        _ => throw new InvalidCastException(),
    };

    private static long ToLong(object v) => v switch
    {
        long l => l,
        int i => i,
        short s => s,
        sbyte sb => sb,
        byte b => b,
        ushort us => us,
        uint ui => ui,
        ulong ul => checked((long)ul),
        bool b => b ? 1 : 0,
        double d => checked((long)Math.Round(d)),
        float f => checked((long)Math.Round(f)),
        string s => long.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture),
        IConvertible c when v is not DateTime => c.ToInt64(CultureInfo.InvariantCulture),
        _ => throw new InvalidCastException(),
    };

    private static bool ToBool(object v) => v switch
    {
        bool b => b,
        string s => s.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "on" or "yes" => true,
            "false" or "0" or "off" or "no" => false,
            _ => throw new FormatException(),
        },
        IConvertible c when v is not DateTime => c.ToDouble(CultureInfo.InvariantCulture) != 0,
        _ => throw new InvalidCastException(),
    };

    private static string ToText(object v) => v switch
    {
        string s => s,
        LocalizedText lt => lt.Text ?? "",
        DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>Ostrich data type for an OPC UA built-in type, or null if it cannot be historised.</summary>
    public static string? OstrichType(BuiltInType t) => t switch
    {
        BuiltInType.Boolean => "bool",
        BuiltInType.SByte or BuiltInType.Byte or BuiltInType.Int16 or BuiltInType.UInt16 or BuiltInType.Int32
            or BuiltInType.UInt32 or BuiltInType.Int64 or BuiltInType.UInt64 or BuiltInType.Enumeration => "long",
        BuiltInType.Float or BuiltInType.Double => "double",
        BuiltInType.String or BuiltInType.LocalizedText or BuiltInType.DateTime or BuiltInType.Guid => "string",
        _ => null,
    };
}
