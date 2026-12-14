using System.Data;
using Npgsql;

namespace Ostrich.Server.Data;

/// <summary>
/// Writes many tags with few statements: each statement inserts up to <see cref="Size"/> tags from
/// column arrays (unnest). Per-statement triggers (the collector config revision) then fire once per
/// batch instead of once per tag, so 40,000 tags take seconds.
/// </summary>
internal static class TagBatch
{
    public const int Size = 1000;

    /// <summary>
    /// INSERT ... SELECT FROM unnest of one array per column of <see cref="ConfigRepository.TagColumns"/>
    /// (same order as <see cref="Parameters"/>). Add ON CONFLICT / RETURNING after it.
    /// </summary>
    public static readonly string Insert =
        $"INSERT INTO ostrich.tag ({ConfigRepository.TagColumns}) SELECT * FROM unnest(" +
        "$1::text[], $2::text[], $3::text[], $4::text[], $5::text[], $6::float8[], $7::float8[], $8::int[], $9::text[], $10::int[], " +
        "$11::text[], $12::float8[], $13::float8[], $14::interval[], $15::float8[], $16::float8[], $17::interval[], $18::interval[], $19::bool[], $20::bool[], " +
        "$21::interval[], $22::text[], $23::bool[])";

    private static IEnumerable<object> Parameters(Tag[] t) =>
    [
        t.Select(x => x.Name).ToArray(), t.Select(x => x.Description).ToArray(), t.Select(x => x.DataType).ToArray(),
        t.Select(x => x.SignalType).ToArray(), t.Select(x => x.Unit).ToArray(), t.Select(x => x.SpanLo).ToArray(),
        t.Select(x => x.SpanHi).ToArray(), t.Select(x => x.SourceId).ToArray(), t.Select(x => x.SourceAddr).ToArray(),
        t.Select(x => x.SampleMs).ToArray(), t.Select(x => x.LogMode).ToArray(), t.Select(x => x.ExcDev).ToArray(),
        t.Select(x => x.ExcDevPct).ToArray(), t.Select(x => x.ExcMax).ToArray(), t.Select(x => x.CompDev).ToArray(),
        t.Select(x => x.CompDevPct).ToArray(), t.Select(x => x.CompMin).ToArray(), t.Select(x => x.CompMax).ToArray(),
        t.Select(x => x.Step).ToArray(), t.Select(x => x.IsCounter).ToArray(), t.Select(x => x.RatePeriod).ToArray(),
        t.Select(x => x.Area).ToArray(), t.Select(x => x.Enabled).ToArray(),
    ];

    /// <summary>
    /// Runs <paramref name="sql"/> (built on <see cref="Insert"/>) for the tags in batches, calling
    /// <paramref name="row"/> for every row it returns and <paramref name="progress"/> with the number of tags sent so far.
    /// </summary>
    public static async Task RunAsync(NpgsqlConnection conn, IDbTransaction tx, string sql, IReadOnlyList<Tag> tags,
        Action<NpgsqlDataReader>? row = null, Action<int>? progress = null, CancellationToken ct = default)
    {
        var done = 0;
        foreach (var chunk in tags.Chunk(Size))
        {
            ct.ThrowIfCancellationRequested();
            await using var cmd = new NpgsqlCommand(sql, conn, (NpgsqlTransaction)tx);
            foreach (var p in Parameters(chunk)) cmd.Parameters.Add(new NpgsqlParameter { Value = p });
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct)) row?.Invoke(reader);
            }
            done += chunk.Length;
            progress?.Invoke(done);
        }
    }
}
