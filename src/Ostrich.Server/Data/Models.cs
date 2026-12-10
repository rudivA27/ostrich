using Ostrich.Core.Protocol;

namespace Ostrich.Server.Data;

public sealed class Collector
{
    public int CollectorId { get; set; }
    public string Name { get; set; } = "";
    public string? Host { get; set; }
    public string? Version { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    // From collector_status (null until the collector reports).
    public DateTime? ReportedAt { get; set; }
    public string? State { get; set; }
    public double? ValuesPerSec { get; set; }
    public long? BufferRows { get; set; }
    public string? LastError { get; set; }
    public int SourceCount { get; set; }
}

public sealed class Source
{
    public int SourceId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "opcua";
    public int? CollectorId { get; set; }
    public string? CollectorName { get; set; }
    public string? Endpoint { get; set; }
    public bool Enabled { get; set; } = true;
    public int TagCount { get; set; }
    public OpcUaSettings OpcUa { get; set; } = new();
}

public sealed class SignalType
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string LogMode { get; set; } = "filtered";
    public double? ExcDev { get; set; }
    public double? ExcDevPct { get; set; }
    public TimeSpan? ExcMax { get; set; }
    public double? CompDev { get; set; }
    public double? CompDevPct { get; set; }
    public TimeSpan CompMin { get; set; }
    public TimeSpan? CompMax { get; set; }
    public bool Step { get; set; }
    public int TagCount { get; set; }
}

public sealed class Tag
{
    public int TagId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string DataType { get; set; } = "double";
    public string SignalType { get; set; } = "analog";
    public string? Unit { get; set; }
    public double? SpanLo { get; set; }
    public double? SpanHi { get; set; }
    public int SourceId { get; set; }
    public string? SourceName { get; set; }
    public string SourceAddr { get; set; } = "";
    public int SampleMs { get; set; } = 1000;
    public string? LogMode { get; set; }
    public double? ExcDev { get; set; }
    public double? ExcDevPct { get; set; }
    public TimeSpan? ExcMax { get; set; }
    public double? CompDev { get; set; }
    public double? CompDevPct { get; set; }
    public TimeSpan? CompMin { get; set; }
    public TimeSpan? CompMax { get; set; }
    public bool? Step { get; set; }
    public bool IsCounter { get; set; }
    public string? Area { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime UpdatedAt { get; set; }
    // Effective filter settings (tag override, else signal-type default).
    public string? EffLogMode { get; set; }
    public double? EffExcDev { get; set; }
    public double? EffCompDev { get; set; }
    public TimeSpan? EffCompMax { get; set; }

    public static readonly string[] DataTypes = ["double", "long", "bool", "string"];
    public static readonly string[] LogModes = ["filtered", "on_change", "all"];
}

public sealed record TagQuery(string? Search = null, int? SourceId = null, string? SignalType = null, string? Area = null,
    bool? Enabled = null, int Page = 0, int PageSize = 100);

public sealed record TagPage(IReadOnlyList<Tag> Items, int Total);

public sealed class Setting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";   // JSON
    public string? Description { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed record AuditEntry(long AuditId, DateTime At, string Actor, string Action, string Entity, string? EntityKey,
    string? OldValue, string? NewValue);

public sealed record Overview(string PostgresVersion, string? TimescaleVersion, long DatabaseBytes, long RawBytes,
    long RawRowsEstimate, int Tags, int EnabledTags, int Sources, int Collectors, int Users, string LicenceTier, int? LicenceLimit,
    string SiteName);
