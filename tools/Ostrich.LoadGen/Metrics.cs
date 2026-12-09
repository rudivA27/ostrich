using System.Collections.Concurrent;

namespace Ostrich.LoadGen;

/// <summary>Thread-safe counters shared by the writers and the reporter.</summary>
public sealed class Metrics
{
    private long _rows;
    private long _batches;
    private long _errors;
    private readonly ConcurrentQueue<double> _batchMs = new();
    private readonly ConcurrentDictionary<int, double> _lagSeconds = new();

    public long Rows => Interlocked.Read(ref _rows);
    public long Batches => Interlocked.Read(ref _batches);
    public long Errors => Interlocked.Read(ref _errors);

    public void RecordBatch(int rows, double milliseconds)
    {
        Interlocked.Add(ref _rows, rows);
        Interlocked.Increment(ref _batches);
        _batchMs.Enqueue(milliseconds);
    }

    public void RecordError() => Interlocked.Increment(ref _errors);

    /// <summary>How far behind real time a writer is (seconds between the data's timestamp and now).</summary>
    public void RecordLag(int writer, double seconds) => _lagSeconds[writer] = seconds;

    public double CurrentMaxLag => _lagSeconds.IsEmpty ? 0 : _lagSeconds.Values.Max();

    /// <summary>Batch latencies since the last call, sorted ascending.</summary>
    public double[] DrainBatchLatencies()
    {
        var list = new List<double>();
        while (_batchMs.TryDequeue(out var ms)) list.Add(ms);
        list.Sort();
        return list.ToArray();
    }

    public static double Percentile(double[] sorted, double p) =>
        sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
}
