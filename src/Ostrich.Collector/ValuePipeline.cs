using System.Collections.Concurrent;
using System.Threading.Channels;
using Ostrich.Core;
using Ostrich.Core.Filtering;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>
/// Runs every tag's <see cref="TagFilter"/> and queues the values to store for the uploader.
/// Drivers call <see cref="OnValue"/> from their own threads; each tag is locked separately.
/// </summary>
public sealed class ValuePipeline
{
    private readonly ConcurrentDictionary<int, TagFilter> _filters = new();
    private readonly Channel<TagValue> _out = Channel.CreateUnbounded<TagValue>(new UnboundedChannelOptions { SingleReader = true });
    private long _received;
    private long _stored;

    public ChannelReader<TagValue> Output => _out.Reader;
    public long Received => Interlocked.Read(ref _received);
    public long Stored => Interlocked.Read(ref _stored);
    public int TagCount => _filters.Count;

    /// <summary>Adds, updates and removes tags to match the configuration. Removed tags store their held value first.</summary>
    public void Configure(IEnumerable<TagConfig> tags)
    {
        var wanted = new HashSet<int>();
        var output = new List<TagValue>();
        foreach (var t in tags)
        {
            wanted.Add(t.TagId);
            var settings = t.Filter with { DataType = t.DataType };
            var f = _filters.GetOrAdd(t.TagId, id => new TagFilter(id, settings));
            lock (f) f.Update(settings, output);
        }
        foreach (var id in _filters.Keys.Where(id => !wanted.Contains(id)).ToList())
        {
            if (_filters.TryRemove(id, out var f)) lock (f) f.Flush(output);
        }
        Emit(output);
    }

    public bool HasTag(int tagId) => _filters.ContainsKey(tagId);

    public void OnValue(TagValue value)
    {
        if (!_filters.TryGetValue(value.TagId, out var f)) return;
        Interlocked.Increment(ref _received);
        var output = new List<TagValue>(2);
        lock (f) f.Process(value, output);
        Emit(output);
    }

    /// <summary>Writes a value-less marker (e.g. Bad_NoCommunication) for the given tags.</summary>
    public void MarkNoData(IEnumerable<int> tagIds, DateTimeOffset at, StatusCode quality)
    {
        var output = new List<TagValue>();
        foreach (var id in tagIds)
        {
            if (!_filters.TryGetValue(id, out var f)) continue;
            lock (f) f.MarkNoData(at, quality, output);
        }
        Emit(output);
    }

    /// <summary>Heartbeats (ExcMax / CompMax) for every tag.</summary>
    public void Tick(DateTimeOffset now)
    {
        var output = new List<TagValue>();
        foreach (var f in _filters.Values)
        {
            lock (f) f.Tick(now, output);
        }
        Emit(output);
    }

    /// <summary>Stores every held value (before shutdown).</summary>
    public void FlushAll()
    {
        var output = new List<TagValue>();
        foreach (var f in _filters.Values)
        {
            lock (f) f.Flush(output);
        }
        Emit(output);
    }

    public void Complete() => _out.Writer.TryComplete();

    private void Emit(List<TagValue> values)
    {
        foreach (var v in values)
        {
            _out.Writer.TryWrite(v);
        }
        Interlocked.Add(ref _stored, values.Count);
    }
}

/// <summary>Runs the heartbeat timer of the pipeline.</summary>
public sealed class PipelineTicker(ValuePipeline pipeline) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) pipeline.Tick(DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) { }
    }
}
