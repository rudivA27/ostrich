using System.Diagnostics;
using System.Globalization;
using Npgsql;

namespace Ostrich.LoadGen;

/// <summary>Writes a metrics line every interval to the console and to metrics.csv, and probes the database.</summary>
public sealed class Reporter(Options options, Metrics metrics, IReadOnlyList<LoadTag> tags)
{
    public sealed record Sample(DateTimeOffset At, double RowsPerSecond, double P50Ms, double P95Ms, double MaxMs, double LagSeconds,
        long DbBytes, long CompressedChunks, double ProbeHourMs, double Probe100TagsMs);

    public List<Sample> Samples { get; } = new();

    private long _dbBytes;
    private long _compressedChunks;
    private double _probeHourMs;
    private double _probe100Ms;

    public async Task RunAsync(string csvPath, CancellationToken ct)
    {
        await using var csv = new StreamWriter(csvPath, append: false);
        await csv.WriteLineAsync("utc,rows_total,rows_per_sec,batch_p50_ms,batch_p95_ms,batch_max_ms,lag_s,db_bytes,compressed_chunks,probe_1tag_1h_ms,probe_100tags_10min_ms,errors");

        var lastRows = metrics.Rows;
        var lastAt = Stopwatch.GetTimestamp();
        var lastProbe = DateTimeOffset.MinValue;

        using var timer = new PeriodicTimer(options.ReportEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (DateTimeOffset.UtcNow - lastProbe >= options.ProbeEvery)
                {
                    await ProbeAsync(ct);
                    lastProbe = DateTimeOffset.UtcNow;
                }

                var now = Stopwatch.GetTimestamp();
                var rows = metrics.Rows;
                var rate = (rows - lastRows) / Stopwatch.GetElapsedTime(lastAt, now).TotalSeconds;
                lastRows = rows;
                lastAt = now;

                var lat = metrics.DrainBatchLatencies();
                var s = new Sample(DateTimeOffset.UtcNow, rate, Metrics.Percentile(lat, 0.5), Metrics.Percentile(lat, 0.95),
                    lat.Length == 0 ? 0 : lat[^1], metrics.CurrentMaxLag, _dbBytes, _compressedChunks, _probeHourMs, _probe100Ms);
                Samples.Add(s);

                var inv = CultureInfo.InvariantCulture;
                await csv.WriteLineAsync(string.Join(',',
                    s.At.ToString("O", inv), rows.ToString(inv), rate.ToString("F0", inv), s.P50Ms.ToString("F1", inv), s.P95Ms.ToString("F1", inv),
                    s.MaxMs.ToString("F1", inv), s.LagSeconds.ToString("F1", inv), s.DbBytes.ToString(inv), s.CompressedChunks.ToString(inv),
                    s.ProbeHourMs.ToString("F1", inv), s.Probe100TagsMs.ToString("F1", inv), metrics.Errors.ToString(inv)));
                await csv.FlushAsync(ct);

                Console.WriteLine(
                    $"{s.At:HH:mm:ss}  {rate,9:N0} rows/s (target {options.TargetRowsPerSecond:N0})  batch p95 {s.P95Ms,6:F0} ms  lag {s.LagSeconds,5:F1} s  " +
                    $"db {s.DbBytes / 1e9,7:F2} GB  errors {metrics.Errors}");
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = new NpgsqlConnection(options.Connection);
            await conn.OpenAsync(ct);

            await using (var cmd = new NpgsqlCommand("SELECT pg_database_size(current_database())", conn))
                _dbBytes = (long)(await cmd.ExecuteScalarAsync(ct))!;
            await using (var cmd = new NpgsqlCommand(
                "SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_schema = 'ostrich' AND hypertable_name = 'tag_value' AND is_compressed", conn))
                _compressedChunks = (long)(await cmd.ExecuteScalarAsync(ct))!;

            var one = tags[0].TagId;
            var sw = Stopwatch.StartNew();
            await using (var cmd = new NpgsqlCommand(
                "SELECT count(*), avg(value_double) FROM ostrich.tag_value WHERE tag_id = @t AND ts > now() - interval '1 hour'", conn))
            {
                cmd.Parameters.AddWithValue("t", one);
                await cmd.ExecuteScalarAsync(ct);
            }
            _probeHourMs = sw.Elapsed.TotalMilliseconds;

            var hundred = tags.Take(100).Select(t => t.TagId).ToArray();
            sw.Restart();
            await using (var cmd = new NpgsqlCommand(
                "SELECT tag_id, avg(COALESCE(value_double, value_long)) FROM ostrich.tag_value WHERE tag_id = ANY(@ids) AND ts > now() - interval '10 minutes' GROUP BY tag_id", conn))
            {
                cmd.Parameters.AddWithValue("ids", hundred);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) { }
            }
            _probe100Ms = sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[probe] {ex.Message}");
        }
    }
}
