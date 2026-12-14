using System.Text.Json;
using System.Text.Json.Serialization;
using Ostrich.Core.Filtering;

namespace Ostrich.Core.Protocol;

// Messages between the Ostrich Collector service and the Ostrich Server (HTTP + JSON,
// values in the binary ValueBatchCodec format). The collector authenticates with the header
// "Authorization: OstrichCollector <collectorId>.<key>" after an engineer approves it.

public static class CollectorApi
{
    public const string AuthScheme = "OstrichCollector";
    public const string Enrol = "api/collector/enrol";
    public const string Config = "api/collector/config";
    public const string Values = "api/collector/values";
    public const string Status = "api/collector/status";
    public const string Commands = "api/collector/commands";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
}

public sealed record EnrolRequest(string Name, string Host, string Version);

public sealed record EnrolResponse(int CollectorId, string Key, string State, string Message);

/// <summary>Everything a collector needs to run. <see cref="Revision"/> changes whenever any of it does.</summary>
public sealed class CollectorConfig
{
    public long Revision { get; set; }
    public int CollectorId { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<SourceConfig> Sources { get; set; } = [];
}

public sealed class SourceConfig
{
    public int SourceId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "opcua";
    public string Endpoint { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public OpcUaSettings OpcUa { get; set; } = new();
    public List<TagConfig> Tags { get; set; } = [];
}

public sealed class TagConfig
{
    public int TagId { get; set; }
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public TagDataType DataType { get; set; }
    public int SampleMs { get; set; } = 1000;
    public FilterSettings Filter { get; set; } = new();
}

public sealed class CollectorStatusReport
{
    public string State { get; set; } = "running";     // running | degraded | stopped
    public string Version { get; set; } = "";
    public string Host { get; set; } = "";
    public long ConfigRevision { get; set; }
    public double ValuesPerSec { get; set; }
    public double StoredPerSec { get; set; }
    public long BufferRows { get; set; }
    public long BufferBytes { get; set; }
    public long BufferCapacityBytes { get; set; }
    public string? LastError { get; set; }
    public List<SourceStatus> Sources { get; set; } = [];
    // Diagnostics (0.3.1). Older collectors leave them empty.
    /// <summary>Number of segment files in the store-and-forward buffer.</summary>
    public int BufferFiles { get; set; }
    /// <summary>When the oldest batch still in the buffer was written.</summary>
    public DateTimeOffset? BufferOldest { get; set; }
    /// <summary>Last successful upload of values to the server.</summary>
    public DateTimeOffset? LastUpload { get; set; }
    /// <summary>Last time the server answered the collector (any call).</summary>
    public DateTimeOffset? LastServerContact { get; set; }
    /// <summary>When <see cref="LastError"/> first appeared.</summary>
    public DateTimeOffset? LastErrorAt { get; set; }
    /// <summary>Upload attempts that failed in a row.</summary>
    public int UploadFailures { get; set; }
    /// <summary>Values dropped because the buffer or disk was full, since the service started.</summary>
    public long DroppedValues { get; set; }
    public long UploadedValues { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public string? ServerUrl { get; set; }
    public int? CollectorId { get; set; }
}

public sealed class SourceStatus
{
    public int SourceId { get; set; }
    public string Name { get; set; } = "";
    public string State { get; set; } = "connecting";   // connecting | connected | disconnected | error | disabled
    public string? Error { get; set; }
    public int Tags { get; set; }
    public int BadTags { get; set; }
    public DateTimeOffset? ConnectedSince { get; set; }
    public string? ServerProduct { get; set; }
    /// <summary>Server certificate the collector refused, so an engineer can trust it in the web interface.</summary>
    public RejectedCertificate? RejectedCertificate { get; set; }
}

public sealed record RejectedCertificate(string Thumbprint, string Subject, DateTimeOffset NotAfter);

/// <summary>A request from the web interface that a collector carries out (it can reach the OPC UA server).</summary>
public sealed class CollectorCommand
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Type { get; set; } = "browse";         // browse | browse-tree | read
    public int SourceId { get; set; }
    /// <summary>Node to browse from (null = Objects folder), or nodes to read separated by newlines.</summary>
    public string? NodeId { get; set; }
    public int MaxNodes { get; set; } = 5000;

    /// <summary>Most values one folder listing ("browse") returns; the web page shows them all as rows.</summary>
    public const int MaxListNodes = 10_000;
    /// <summary>
    /// Most values one "browse-tree" returns (select everything below a folder). Well above the largest
    /// sites (~40,000 tags), so a whole server can be selected in one go.
    /// </summary>
    public const int MaxTreeNodes = 200_000;
    /// <summary>How long a collector may spend on one command: a big tree on a slow server takes minutes.</summary>
    public static TimeSpan Timeout(string type) => type == "browse-tree" ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(60);
}

public sealed class CommandResult
{
    public Guid Id { get; set; }
    public string? Error { get; set; }
    public List<BrowseNode> Nodes { get; set; } = [];
    public bool Truncated { get; set; }
}

public sealed class BrowseNode
{
    /// <summary>Node id with the namespace URI (nsu=...), which stays valid if namespace indexes change.</summary>
    public string NodeId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>Path of display names from the browse start, separated by '/'.</summary>
    public string Path { get; set; } = "";
    public string NodeClass { get; set; } = "";          // Object | Variable
    public bool HasChildren { get; set; }
    public string? DataType { get; set; }                // OPC UA built-in type name, e.g. Double, Boolean
    public bool IsArray { get; set; }
    public string? Description { get; set; }
    public string? Unit { get; set; }
    public double? RangeLow { get; set; }
    public double? RangeHigh { get; set; }
    public string? Value { get; set; }
    public string? Quality { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
}
