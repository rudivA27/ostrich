using Dapper;
using Ostrich.Core;
using Ostrich.Server.Auth;

namespace Ostrich.Server.Data;

public sealed record LastValue(int TagId, DateTime Ts, double? ValueDouble, long? ValueLong, bool? ValueBool, string? ValueText, int Quality)
{
    public StatusCode Status => StatusCode.FromDatabase(Quality);

    public string Display => ValueText ?? (ValueBool is { } b ? (b ? "true" : "false") : ValueLong?.ToString("N0")
        ?? (ValueDouble is { } d ? d.ToString(Math.Abs(d) >= 1000 ? "N1" : "0.###") : "—"));
}

public sealed record TrendPoint(long T, double? V, int Q);

public sealed record TrendSeries(int TagId, string Name, string? Unit, string DataType, bool Step, bool Decimated, List<TrendPoint> Points);

public sealed record RawRow(DateTime Ts, string Value, int Quality, DateTime? ServerTs)
{
    public StatusCode Status => StatusCode.FromDatabase(Quality);
}

/// <summary>Reads logged values for the trend and the tag list.</summary>
public sealed class HistoryRepository(Db db)
{
    public async Task<Dictionary<int, LastValue>> GetLastValuesAsync(IReadOnlyCollection<int> tagIds)
    {
        if (tagIds.Count == 0) return [];
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<LastValue>("SELECT * FROM ostrich.last_values(@ids)", new { ids = tagIds.ToArray() });
        return rows.GroupBy(r => r.TagId).ToDictionary(g => g.Key, g => g.MaxBy(r => r.Ts)!);
    }

    private sealed record TagInfo(int TagId, string Name, string? Unit, string DataType, bool Step);

    /// <summary>
    /// Values of numeric tags between <paramref name="start"/> and <paramref name="end"/>, plus the
    /// value just before and just after so lines reach the edges. When a tag has more than
    /// <paramref name="maxPoints"/> values in the range, each time bucket is reduced to its first,
    /// minimum, maximum and last value, which keeps peaks visible.
    /// </summary>
    public async Task<List<TrendSeries>> GetTrendAsync(IReadOnlyList<int> tagIds, DateTime start, DateTime end, int maxPoints)
    {
        maxPoints = Math.Clamp(maxPoints, 100, 20_000);
        await using var c = await db.OpenAsync();
        var tags = (await c.QueryAsync<TagInfo>(@"
            SELECT e.tag_id, e.name, t.unit, e.data_type, COALESCE(e.step, false) OR e.data_type IN ('bool', 'long') AND e.log_mode = 'on_change' AS step
            FROM ostrich.tag_effective e JOIN ostrich.tag t USING (tag_id) WHERE e.tag_id = ANY(@ids)", new { ids = tagIds.ToArray() }))
            .ToDictionary(t => t.TagId);
        var result = new List<TrendSeries>();
        foreach (var id in tagIds)
        {
            if (!tags.TryGetValue(id, out var tag)) continue;
            if (tag.DataType == "string")
            {
                result.Add(new TrendSeries(id, tag.Name, tag.Unit, tag.DataType, true, false, []));
                continue;
            }
            const string value = "COALESCE(value_double, value_long::double precision, CASE WHEN value_bool THEN 1.0 WHEN NOT value_bool THEN 0.0 END)";
            var count = await c.ExecuteScalarAsync<long>(
                "SELECT count(*) FROM ostrich.tag_value WHERE tag_id = @id AND ts >= @start AND ts <= @end", new { id, start, end });
            List<TrendPoint> points;
            bool decimated = count > maxPoints;
            if (!decimated)
            {
                points = (await c.QueryAsync<TrendPoint>($@"
                    SELECT (extract(epoch FROM ts) * 1000)::bigint AS t, {value} AS v, quality AS q
                    FROM ostrich.tag_value WHERE tag_id = @id AND ts >= @start AND ts <= @end ORDER BY ts",
                    new { id, start, end })).ToList();
            }
            else
            {
                var bucket = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond, (end - start).Ticks / Math.Max(1, maxPoints / 4)));
                points = (await c.QueryAsync<TrendPoint>($@"
                    WITH b AS (
                      SELECT time_bucket(@bucket, ts) AS bt,
                             first({value}, ts) AS f, min({value}) AS mn, max({value}) AS mx, last({value}, ts) AS l,
                             first(ts, ts) AS ft, last(ts, ts) AS lt, max(quality) FILTER (WHERE quality <> 0) AS badq
                      FROM ostrich.tag_value WHERE tag_id = @id AND ts >= @start AND ts <= @end
                      GROUP BY bt)
                    SELECT t, v, q FROM (
                      SELECT (extract(epoch FROM ft) * 1000)::bigint AS t, f AS v, COALESCE(badq, 0) AS q, 1 AS o FROM b
                      UNION ALL SELECT (extract(epoch FROM bt + @bucket / 3) * 1000)::bigint, mn, 0, 2 FROM b WHERE mn IS NOT NULL
                      UNION ALL SELECT (extract(epoch FROM bt + 2 * @bucket / 3) * 1000)::bigint, mx, 0, 3 FROM b WHERE mx IS NOT NULL
                      UNION ALL SELECT (extract(epoch FROM lt) * 1000)::bigint, l, COALESCE(badq, 0), 4 FROM b) x
                    ORDER BY t, o", new { id, start, end, bucket })).ToList();
            }
            var before = await c.QuerySingleOrDefaultAsync<TrendPoint>($@"
                SELECT (extract(epoch FROM ts) * 1000)::bigint AS t, {value} AS v, quality AS q FROM ostrich.tag_value
                WHERE tag_id = @id AND ts < @start ORDER BY ts DESC LIMIT 1", new { id, start });
            var after = await c.QuerySingleOrDefaultAsync<TrendPoint>($@"
                SELECT (extract(epoch FROM ts) * 1000)::bigint AS t, {value} AS v, quality AS q FROM ostrich.tag_value
                WHERE tag_id = @id AND ts > @end ORDER BY ts LIMIT 1", new { id, end });
            if (before is not null) points.Insert(0, before);
            if (after is not null) points.Add(after);
            else if (points.Count > 0 && points[^1] is { V: not null } lastPoint && StatusCode.FromDatabase(lastPoint.Q).IsGood)
            {
                // The newest stored value still holds (the source only reports changes beyond the deadband): extend it.
                var edge = new DateTimeOffset(DateTime.SpecifyKind(end < DateTime.UtcNow ? end : DateTime.UtcNow, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
                if (edge > lastPoint.T) points.Add(lastPoint with { T = edge });
            }
            result.Add(new TrendSeries(id, tag.Name, tag.Unit, tag.DataType, tag.Step, decimated, points));
        }
        return result;
    }

    /// <summary>Stored values of one tag, newest first.</summary>
    public async Task<List<RawRow>> GetRawAsync(int tagId, DateTime start, DateTime end, int limit = 1000)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<RawRow>(@"
            SELECT ts, COALESCE(value_double::text, value_long::text, value_bool::text, '') AS value, quality, server_ts
            FROM ostrich.tag_value WHERE tag_id = @tagId AND ts >= @start AND ts <= @end
            UNION ALL
            SELECT ts, COALESCE(value_text, ''), quality, server_ts
            FROM ostrich.tag_value_text WHERE tag_id = @tagId AND ts >= @start AND ts <= @end
            ORDER BY ts DESC LIMIT @limit", new { tagId, start, end, limit })).ToList();
    }
}

public static class HistoryEndpoints
{
    public static void MapHistoryApi(this WebApplication app)
    {
        var viewer = new Microsoft.AspNetCore.Authorization.AuthorizeAttribute { Roles = Roles.Viewer };
        app.MapGet("/api/history/trend", async (string tags, DateTimeOffset start, DateTimeOffset end, int? points, HistoryRepository history) =>
        {
            var ids = tags.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => int.TryParse(s, out var i) ? i : 0).Where(i => i > 0).Take(16).ToList();
            if (ids.Count == 0 || end <= start) return Results.BadRequest("Choose tags and a time range.");
            return Results.Json(await history.GetTrendAsync(ids, start.UtcDateTime, end.UtcDateTime, points ?? 2000));
        }).RequireAuthorization(viewer);
    }
}
