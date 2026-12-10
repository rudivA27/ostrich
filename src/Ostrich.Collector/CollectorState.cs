namespace Ostrich.Collector;

/// <summary>Counters and errors shared by the collector's services, for status reports.</summary>
public sealed class CollectorState
{
    private long _uploaded;
    private long _dropped;

    public long Uploaded => Interlocked.Read(ref _uploaded);
    public long Dropped => Interlocked.Read(ref _dropped);
    public string? UploadError { get; set; }
    public string? ConfigError { get; set; }
    public DateTimeOffset? LastUpload { get; private set; }
    public bool Approved { get; set; }

    public void RecordUpload(int rows)
    {
        Interlocked.Add(ref _uploaded, rows);
        LastUpload = DateTimeOffset.UtcNow;
        UploadError = null;
    }

    public void RecordDropped(int rows) => Interlocked.Add(ref _dropped, rows);
}
