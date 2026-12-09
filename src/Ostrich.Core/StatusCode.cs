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

    public QualityClass Class => (Code >> 30) switch
    {
        0 => QualityClass.Good,
        1 => QualityClass.Uncertain,
        _ => QualityClass.Bad,
    };

    public bool IsGood => Class == QualityClass.Good;

    /// <summary>The value as stored in the database's integer column.</summary>
    public int ToDatabase() => unchecked((int)Code);

    public static StatusCode FromDatabase(int value) => new(unchecked((uint)value));

    public override string ToString() => $"0x{Code:X8} ({Class})";
}
