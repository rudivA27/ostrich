namespace Ostrich.Core;

/// <summary>Severity of an OPC UA status code.</summary>
public enum QualityClass
{
    Good,
    Uncertain,
    Bad,
}

/// <summary>
/// A 32-bit OPC UA status code. The top two bits give the severity:
/// 00 = Good, 01 = Uncertain, 1x = Bad. Stored in PostgreSQL as a signed integer
/// with the same bit pattern.
/// </summary>
public readonly record struct StatusCode(uint Code)
{
    public static readonly StatusCode Good = new(0x00000000);
    public static readonly StatusCode Uncertain = new(0x40000000);
    public static readonly StatusCode Bad = new(0x80000000);
    /// <summary>Bad_NoCommunication: written as a "no data" marker when a source disconnects.</summary>
    public static readonly StatusCode BadNoCommunication = new(0x80310000);
    /// <summary>Bad_Shutdown: written as a "no data" marker when the collector stops.</summary>
    public static readonly StatusCode BadShutdown = new(0x800C0000);
    /// <summary>Bad_TypeMismatch: the source value could not be converted to the tag's data type.</summary>
    public static readonly StatusCode BadTypeMismatch = new(0x80740000);
    /// <summary>Bad_ConfigurationError: the tag's address is not valid on the source.</summary>
    public static readonly StatusCode BadConfigurationError = new(0x80890000);
    /// <summary>Bad_NodeIdUnknown: the source does not have the tag's node.</summary>
    public static readonly StatusCode BadNodeIdUnknown = new(0x80340000);

    public QualityClass Class => (Code >> 30) switch
    {
        0 => QualityClass.Good,
        1 => QualityClass.Uncertain,
        _ => QualityClass.Bad,
    };

    public bool IsGood => Class == QualityClass.Good;

    public bool IsBad => Class == QualityClass.Bad;

    /// <summary>The value as stored in the database's integer column.</summary>
    public int ToDatabase() => unchecked((int)Code);

    public static StatusCode FromDatabase(int value) => new(unchecked((uint)value));

    /// <summary>Short readable name for well-known codes, else the hex code.</summary>
    public string Name => (Code & 0xFFFF0000) switch
    {
        0x00000000 => "Good",
        0x40000000 => "Uncertain",
        0x80000000 => "Bad",
        0x80310000 => "Bad_NoCommunication",
        0x800C0000 => "Bad_Shutdown",
        0x80740000 => "Bad_TypeMismatch",
        0x80890000 => "Bad_ConfigurationError",
        0x80340000 => "Bad_NodeIdUnknown",
        0x80330000 => "Bad_NodeIdInvalid",
        0x808A0000 => "Bad_NotConnected",
        0x808B0000 => "Bad_DeviceFailure",
        0x808C0000 => "Bad_SensorFailure",
        0x808D0000 => "Bad_OutOfService",
        0x80320000 => "Bad_WaitingForInitialData",
        0x40920000 => "Uncertain_LastUsableValue",
        0x40930000 => "Uncertain_SubstituteValue",
        0x40940000 => "Uncertain_InitialValue",
        0x40950000 => "Uncertain_SensorNotAccurate",
        0x40960000 => "Uncertain_EngineeringUnitsExceeded",
        0x40970000 => "Uncertain_SubNormal",
        0x00960000 => "Good_LocalOverride",
        _ => $"0x{Code:X8}",
    };

    public override string ToString() => $"0x{Code:X8} ({Class})";
}
