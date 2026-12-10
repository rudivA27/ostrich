using Npgsql;
using NpgsqlTypes;
using Ostrich.Core;

namespace Ostrich.Server.Collection;

/// <summary>
/// Writes uploaded values to the raw hypertables. Duplicates (a batch sent twice after a lost
/// reply) are ignored, so uploads can always be retried safely.
/// </summary>
public sealed class ValueWriter(NpgsqlDataSource dataSource, ILogger<ValueWriter> logger)
{
    private long _rows;
    public long RowsWritten => Interlocked.Read(ref _rows);

    public async Task<int> WriteAsync(IReadOnlyList<TagValue> values, CancellationToken ct)
    {
        var numeric = values.Where(v => !v.IsText).ToList();
        var text = values.Where(v => v.IsText).ToList();
        var written = 0;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (numeric.Count > 0)
        {
            await using var cmd = new NpgsqlCommand(@"
                WITH ins AS (
                  INSERT INTO ostrich.tag_value (tag_id, ts, value_double, value_long, value_bool, quality, server_ts)
                  SELECT * FROM unnest(@tag, @ts, @d, @l, @b, @q, @sts)
                  ON CONFLICT DO NOTHING
                  RETURNING tag_id, ts),
                -- Late values (from a collector's buffer) change rollups already calculated: mark them.
                late AS (
                  INSERT INTO ostrich.rollup_dirty (tag_id, hour)
                  SELECT DISTINCT i.tag_id, h
                  FROM ins i
                  CROSS JOIN ostrich.rollup_state s
                  CROSS JOIN LATERAL generate_series(ostrich.bucket_of(i.ts, interval '1 hour', ostrich.site_tz()) - interval '1 hour',
                                                     ostrich.bucket_of(i.ts, interval '1 hour', ostrich.site_tz()) + interval '1 hour',
                                                     interval '1 hour') h
                  WHERE s.level = '1m' AND i.ts < s.done_until AND h < s.done_until
                  ON CONFLICT DO NOTHING)
                SELECT count(*) FROM ins", conn, tx);
            cmd.Parameters.Add(new NpgsqlParameter<int[]>("tag", numeric.Select(v => v.TagId).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<DateTime[]>("ts", numeric.Select(v => v.Timestamp.UtcDateTime).ToArray()) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz });
            cmd.Parameters.Add(new NpgsqlParameter<double?[]>("d", numeric.Select(v => v.Double).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<long?[]>("l", numeric.Select(v => v.Long).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<bool?[]>("b", numeric.Select(v => v.Bool).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<int[]>("q", numeric.Select(v => v.Quality.ToDatabase()).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<DateTime?[]>("sts", numeric.Select(v => v.ServerTimestamp?.UtcDateTime).ToArray()) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz });
            written += Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }
        if (text.Count > 0)
        {
            await using var cmd = new NpgsqlCommand(@"
                INSERT INTO ostrich.tag_value_text (tag_id, ts, value_text, quality, server_ts)
                SELECT * FROM unnest(@tag, @ts, @t, @q, @sts)
                ON CONFLICT DO NOTHING", conn, tx);
            cmd.Parameters.Add(new NpgsqlParameter<int[]>("tag", text.Select(v => v.TagId).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<DateTime[]>("ts", text.Select(v => v.Timestamp.UtcDateTime).ToArray()) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz });
            cmd.Parameters.Add(new NpgsqlParameter<string?[]>("t", text.Select(v => v.Text).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<int[]>("q", text.Select(v => v.Quality.ToDatabase()).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<DateTime?[]>("sts", text.Select(v => v.ServerTimestamp?.UtcDateTime).ToArray()) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz });
            written += await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        Interlocked.Add(ref _rows, written);
        if (written < values.Count) logger.LogDebug("{Dupes} duplicate values ignored", values.Count - written);
        return written;
    }
}
