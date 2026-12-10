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
                INSERT INTO ostrich.tag_value (tag_id, ts, value_double, value_long, value_bool, quality, server_ts)
                SELECT * FROM unnest(@tag, @ts, @d, @l, @b, @q, @sts)
                ON CONFLICT DO NOTHING", conn, tx);
            cmd.Parameters.Add(new NpgsqlParameter<int[]>("tag", numeric.Select(v => v.TagId).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<DateTime[]>("ts", numeric.Select(v => v.Timestamp.UtcDateTime).ToArray()) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz });
            cmd.Parameters.Add(new NpgsqlParameter<double?[]>("d", numeric.Select(v => v.Double).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<long?[]>("l", numeric.Select(v => v.Long).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<bool?[]>("b", numeric.Select(v => v.Bool).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<int[]>("q", numeric.Select(v => v.Quality.ToDatabase()).ToArray()));
            cmd.Parameters.Add(new NpgsqlParameter<DateTime?[]>("sts", numeric.Select(v => v.ServerTimestamp?.UtcDateTime).ToArray()) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz });
            written += await cmd.ExecuteNonQueryAsync(ct);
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
