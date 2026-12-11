namespace Ostrich.Collector;

/// <summary>Counters and errors shared by the collector's services, for status reports and diagnostics.</summary>
public sealed class CollectorState
{
    private long _uploaded;
    private long _dropped;
    private int _uploadFailures;
    private string? _uploadError;
    private string? _configError;

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public long Uploaded => Interlocked.Read(ref _uploaded);
    public long Dropped => Interlocked.Read(ref _dropped);
    public int UploadFailures => Volatile.Read(ref _uploadFailures);
    public DateTimeOffset? LastUpload { get; private set; }
    /// <summary>Last time the server answered any call (config, values, status).</summary>
    public DateTimeOffset? LastServerContact { get; private set; }
    public DateTimeOffset? UploadErrorAt { get; private set; }
    public DateTimeOffset? ConfigErrorAt { get; private set; }
    public bool Approved { get; set; }

    public string? UploadError
    {
        get => _uploadError;
        set
        {
            if (value is not null && _uploadError is null) UploadErrorAt = DateTimeOffset.UtcNow;
            if (value is null) UploadErrorAt = null;
            _uploadError = value;
        }
    }

    public string? ConfigError
    {
        get => _configError;
        set
        {
            if (value is not null && _configError is null) ConfigErrorAt = DateTimeOffset.UtcNow;
            if (value is null) ConfigErrorAt = null;
            _configError = value;
        }
    }

    public void RecordUpload(int rows)
    {
        Interlocked.Add(ref _uploaded, rows);
        LastUpload = DateTimeOffset.UtcNow;
        Volatile.Write(ref _uploadFailures, 0);
        RecordServerContact();
        UploadError = null;
    }

    public void RecordUploadFailure(string error)
    {
        Interlocked.Increment(ref _uploadFailures);
        UploadError = error;
    }

    public void RecordServerContact() => LastServerContact = DateTimeOffset.UtcNow;

    public void RecordDropped(int rows) => Interlocked.Add(ref _dropped, rows);
}
