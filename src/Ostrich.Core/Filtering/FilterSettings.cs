namespace Ostrich.Core.Filtering;

/// <summary>How a tag's values are reduced before they are stored.</summary>
public enum LogMode
{
    /// <summary>Exception deadband, then swinging-door compression (analogues).</summary>
    Filtered,
    /// <summary>Store every change of value or quality (booleans, states, setpoints, strings).</summary>
    OnChange,
    /// <summary>Store every value received (critical or compliance tags).</summary>
    All,
}

/// <summary>
/// Effective logging settings for one tag (tag overrides already merged with its
/// signal-type defaults, percentages already converted to engineering units).
/// </summary>
public sealed record FilterSettings
{
    public LogMode Mode { get; init; } = LogMode.Filtered;
    public TagDataType DataType { get; init; } = TagDataType.Double;
    /// <summary>Exception deviation (engineering units). A value is passed on when it moves more than this.</summary>
    public double ExcDev { get; init; }
    /// <summary>Exception maximum: the current value is passed on at least this often, even when unchanged.</summary>
    public TimeSpan? ExcMax { get; init; }
    /// <summary>Compression deviation (engineering units) for the swinging door.</summary>
    public double CompDev { get; init; }
    /// <summary>Values closer than this to the last stored value are not stored (except quality changes).</summary>
    public TimeSpan CompMin { get; init; }
    /// <summary>Heartbeat: a value is stored at least this often, even when the signal is flat.</summary>
    public TimeSpan? CompMax { get; init; }
    /// <summary>Step (stair-step) signal: no interpolation between stored values.</summary>
    public bool Step { get; init; }

    public static LogMode ParseMode(string? s) => s switch
    {
        "on_change" => LogMode.OnChange,
        "all" => LogMode.All,
        _ => LogMode.Filtered,
    };

    /// <summary>Filtered logging only applies to numbers; other types are logged on change.</summary>
    public LogMode EffectiveMode => Mode == LogMode.Filtered && (DataType is TagDataType.Bool or TagDataType.String || Step)
        ? LogMode.OnChange
        : Mode;
}
