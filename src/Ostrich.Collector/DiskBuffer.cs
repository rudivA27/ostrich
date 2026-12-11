using Ostrich.Core;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>
/// Store-and-forward buffer: batches that could not be uploaded are written as segment files
/// (<c>{sequence}.osv</c>) and sent oldest first when the server is reachable again. Each file is
/// written to a temporary name and renamed, so a crash never leaves a half-written segment.
/// Survives restarts of the service and the computer.
/// </summary>
public sealed class DiskBuffer
{
    private readonly CollectorOptions _options;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly SortedDictionary<long, (string Path, long Bytes, int Rows, DateTimeOffset Written)> _segments = new();
    private long _nextSeq;
    private long _bytes;
    private long _rows;

    public DiskBuffer(CollectorOptions options, ILogger<DiskBuffer> logger)
    {
        _options = options;
        _logger = logger;
        Directory.CreateDirectory(options.BufferDirectory);
        foreach (var tmp in Directory.EnumerateFiles(options.BufferDirectory, "*.tmp")) File.Delete(tmp);
        foreach (var file in Directory.EnumerateFiles(options.BufferDirectory, "*.osv"))
        {
            if (!long.TryParse(Path.GetFileNameWithoutExtension(file), out var seq)) continue;
            var len = new FileInfo(file).Length;
            int rows;
            using (var fs = File.OpenRead(file))
            {
                var header = new byte[8];
                rows = fs.Read(header, 0, 8) == 8 ? ValueBatchCodec.PeekCount(header) : -1;
            }
            if (rows < 0)
            {
                _logger.LogWarning("Moving unreadable buffer file {File} aside", file);
                File.Move(file, file + ".bad", overwrite: true);
                continue;
            }
            _segments[seq] = (file, len, rows, new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero));
            _bytes += len;
            _rows += rows;
            _nextSeq = Math.Max(_nextSeq, seq + 1);
        }
        if (_segments.Count > 0)
            _logger.LogInformation("Disk buffer holds {Rows:N0} values in {Files} files ({Bytes:N0} bytes) from before the last stop", _rows, _segments.Count, _bytes);
    }

    public long Rows { get { lock (_lock) return _rows; } }
    public long Bytes { get { lock (_lock) return _bytes; } }
    public int Segments { get { lock (_lock) return _segments.Count; } }
    public long CapacityBytes => _options.BufferMaxBytes;
    public bool IsEmpty { get { lock (_lock) return _segments.Count == 0; } }
    /// <summary>When the oldest batch still waiting was written, or null when the buffer is empty.</summary>
    public DateTimeOffset? Oldest { get { lock (_lock) return _segments.Count == 0 ? null : _segments.First().Value.Written; } }
    public string? LastError { get; private set; }

    /// <summary>Writes a batch to disk. Returns false (and drops it) when the buffer or the disk is full.</summary>
    public bool Append(byte[] encodedBatch, int rows)
    {
        long seq;
        lock (_lock)
        {
            if (_bytes + encodedBatch.Length > _options.BufferMaxBytes)
            {
                LastError = $"Disk buffer is full ({_bytes:N0} bytes); {rows:N0} values were dropped.";
                return false;
            }
            seq = _nextSeq++;
        }
        try
        {
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_options.BufferDirectory))!).AvailableFreeSpace;
            if (free - encodedBatch.Length < _options.BufferMinFreeBytes)
            {
                LastError = $"Disk is nearly full ({free:N0} bytes free); {rows:N0} values were dropped.";
                return false;
            }
        }
        catch (Exception) { /* free-space check is best effort */ }

        var path = Path.Combine(_options.BufferDirectory, $"{seq:D12}.osv");
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
        {
            fs.Write(encodedBatch);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path);
        lock (_lock)
        {
            _segments[seq] = (path, encodedBatch.Length, rows, DateTimeOffset.UtcNow);
            _bytes += encodedBatch.Length;
            _rows += rows;
        }
        LastError = null;
        return true;
    }

    /// <summary>The oldest segment, or null when empty.</summary>
    public (long Seq, byte[] Data, int Rows)? PeekOldest()
    {
        KeyValuePair<long, (string Path, long Bytes, int Rows, DateTimeOffset Written)> first;
        lock (_lock)
        {
            if (_segments.Count == 0) return null;
            first = _segments.First();
        }
        try
        {
            return (first.Key, File.ReadAllBytes(first.Value.Path), first.Value.Rows);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Cannot read buffer file {File}; moving it aside", first.Value.Path);
            try { File.Move(first.Value.Path, first.Value.Path + ".bad", overwrite: true); } catch { /* ignore */ }
            Remove(first.Key, deleteFile: false);
            return null;
        }
    }

    public void Remove(long seq, bool deleteFile = true)
    {
        (string Path, long Bytes, int Rows, DateTimeOffset Written) seg;
        lock (_lock)
        {
            if (!_segments.Remove(seq, out seg)) return;
            _bytes -= seg.Bytes;
            _rows -= seg.Rows;
        }
        if (deleteFile)
        {
            try { File.Delete(seg.Path); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not delete buffer file {File}", seg.Path); }
        }
    }
}
