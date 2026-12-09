using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Ostrich.Core;

namespace Ostrich.LoadGen;

/// <summary>
/// Writes one share of the tags, second by second, the same way the collector's
/// batch writer will: binary COPY into a temporary staging table, then
/// INSERT ... ON CONFLICT DO NOTHING so replays are harmless.
/// </summary>
public sealed class Writer(int index, IReadOnlyList<LoadTag> tags, Options options, Metrics metrics)
{
    private readonly Random _rng = new(1000 + index);

    public async Task RunAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(options.Connection);
        await conn.OpenAsync(ct);
        await using (var cmd = new NpgsqlCommand(
            "CREATE TEMP TABLE staging (LIKE ostrich.tag_value) ON COMMIT DELETE ROWS", conn))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var batch = new List<TagValue>(options.BatchSize);
        var second = start.ToUnixTimeSeconds();

        while (!ct.IsCancellationRequested)
        {
            var ts = DateTimeOffset.FromUnixTimeSeconds(second);
            if (ts >= end) break;

            // Wait for the second to arrive; if we are behind, write immediately.
            var wait = ts.AddSeconds(1) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);

            foreach (var tag in tags)
            {
                var v = TagSet.Sample(tag, second, options.StoreRatio, _rng, ts);
                if (v is null) continue;
                batch.Add(v.Value);
                if (batch.Count >= options.BatchSize) await FlushAsync(conn, batch, ct);
            }
            if (batch.Count > 0) await FlushAsync(conn, batch, ct);

            metrics.RecordLag(index, (DateTimeOffset.UtcNow - ts).TotalSeconds - 1);
            second++;
        }
    }

    private async Task FlushAsync(NpgsqlConnection conn, List<TagValue> batch, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            await using (var import = await conn.BeginBinaryImportAsync(
                "COPY staging (tag_id, ts, value_double, value_long, value_bool, quality) FROM STDIN (FORMAT BINARY)", ct))
            {
                foreach (var v in batch)
                {
                    await import.StartRowAsync(ct);
                    await import.WriteAsync(v.TagId, NpgsqlDbType.Integer, ct);
                    await import.WriteAsync(v.Timestamp, NpgsqlDbType.TimestampTz, ct);
                    if (v.Double is { } d) await import.WriteAsync(d, NpgsqlDbType.Double, ct); else await import.WriteNullAsync(ct);
                    if (v.Long is { } l) await import.WriteAsync(l, NpgsqlDbType.Bigint, ct); else await import.WriteNullAsync(ct);
                    if (v.Bool is { } b) await import.WriteAsync(b, NpgsqlDbType.Boolean, ct); else await import.WriteNullAsync(ct);
                    await import.WriteAsync(v.Quality.ToDatabase(), NpgsqlDbType.Integer, ct);
                }
                await import.CompleteAsync(ct);
            }
            await using (var insert = new NpgsqlCommand(
                "INSERT INTO ostrich.tag_value SELECT * FROM staging ON CONFLICT DO NOTHING", conn, tx))
            {
                await insert.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            metrics.RecordBatch(batch.Count, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            metrics.RecordError();
            Console.Error.WriteLine($"[writer {index}] batch of {batch.Count} failed: {ex.Message}");
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        finally
        {
            batch.Clear();
        }
    }
}
