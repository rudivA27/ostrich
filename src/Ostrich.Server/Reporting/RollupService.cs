using Dapper;
using Npgsql;

namespace Ostrich.Server.Reporting;

/// <summary>
/// Keeps the calculated rollups (calc_1m, calc_1h, calc_1d) up to date. Each level has a
/// "done until" mark; closed buckets after it are calculated from raw data in order, so a fresh
/// install with existing history catches up on its own. Hours marked dirty (late values from a
/// collector's buffer, or a recalculation request) are recalculated, and the days above them.
/// </summary>
public sealed class RollupService(NpgsqlDataSource dataSource, ILogger<RollupService> logger) : BackgroundService
{
    // Leave a margin after a bucket closes so values still on their way are included.
    private static readonly TimeSpan MinuteGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HourGrace = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DayGrace = TimeSpan.FromMinutes(5);
    private const long LockKey = 0x05_7210_11; // pg_advisory_lock key: one rollup job per database

    public DateTime? LastRun { get; private set; }
    public string? LastError { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        while (!ct.IsCancellationRequested)
        {
            var behind = false;
            try
            {
                behind = await RunOnceAsync(TimeSpan.FromSeconds(20), ct);
                LastRun = DateTime.UtcNow;
                LastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                LastError = ex.Message;
                logger.LogWarning(ex, "Rollup calculation failed; retrying shortly");
                await TrySaveErrorAsync(ex.Message);
            }
            // Catching up: go straight on. Up to date: check again in 10 s.
            if (!behind) await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
    }

    /// <summary>
    /// Does up to <paramref name="budget"/> of work. Returns true when there is more to do.
    /// </summary>
    public async Task<bool> RunOnceAsync(TimeSpan budget, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        if (!await conn.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_lock(@k)", new { k = LockKey })) return false;
        try
        {
            // Share the time between the levels, so after an install with years of history the
            // hourly and daily rollups (which reports read) catch up alongside the minute ones.
            var slice = budget / 5;
            var behind = false;
            behind |= await AdvanceAsync(conn, "1h", DateTime.UtcNow + slice, ct);
            behind |= await AdvanceAsync(conn, "1d", DateTime.UtcNow + slice, ct);
            behind |= await AdvanceAsync(conn, "1m", DateTime.UtcNow + slice, ct);
            behind |= await RecalculateDirtyAsync(conn, DateTime.UtcNow + slice, ct);
            behind |= await CalculatedTagsAsync(conn, DateTime.UtcNow + slice, ct);
            return behind;
        }
        finally
        {
            await conn.ExecuteAsync("SELECT pg_advisory_unlock(@k)", new { k = LockKey });
        }
    }

    private sealed record LevelState(DateTime? DoneUntil, DateTime Target, DateTime? FirstData, DateTime? HourDone);

    private static string TargetSql(string level) => level switch
    {
        "1m" => "date_trunc('minute', now() - @minuteGrace)",
        "1h" => "ostrich.bucket_of(now() - @hourGrace, interval '1 hour', ostrich.site_tz())",
        _ => "ostrich.bucket_of(now() - @dayGrace, interval '1 day', ostrich.site_tz(), ostrich.day_offset())",
    };

    private static string BucketSql(string level, string ts) => level switch
    {
        "1m" => $"date_trunc('minute', {ts})",
        "1h" => $"ostrich.bucket_of({ts}, interval '1 hour', ostrich.site_tz())",
        _ => $"ostrich.bucket_of({ts}, interval '1 day', ostrich.site_tz(), ostrich.day_offset())",
    };

    private static (TimeSpan step, string interval) Step(string level) => level switch
    {
        "1m" => (TimeSpan.FromHours(1), "1 minute"),
        "1h" => (TimeSpan.FromHours(6), "1 hour"),
        _ => (TimeSpan.FromDays(7), "1 day"),
    };

    private async Task<bool> AdvanceAsync(NpgsqlConnection conn, string level, DateTime deadline, CancellationToken ct)
    {
        while (DateTime.UtcNow < deadline)
        {
            var s = await conn.QuerySingleAsync<LevelState>($@"
                SELECT (SELECT done_until FROM ostrich.rollup_state WHERE level = @level) AS done_until,
                       {TargetSql(level)} AS target,
                       {BucketSql(level, "(SELECT ts FROM ostrich.tag_value ORDER BY ts LIMIT 1)")} AS first_data,
                       (SELECT done_until FROM ostrich.rollup_state WHERE level = '1h') AS hour_done",
                new { level, minuteGrace = MinuteGrace, hourGrace = HourGrace, dayGrace = DayGrace });
            var target = s.Target;
            // Days are built from hours: never run ahead of the hourly level.
            if (level == "1d")
            {
                if (s.HourDone is null) return false;
                var lastFullDay = await conn.ExecuteScalarAsync<DateTime>(
                    $"SELECT {BucketSql("1d", "@h")}", new { h = s.HourDone });
                if (lastFullDay < target) target = lastFullDay;
            }
            var done = s.DoneUntil ?? s.FirstData;
            if (done is not null && s.FirstData is not null && s.FirstData > done) done = s.FirstData;
            if (done is null)
            {
                // No data yet: start from now.
                await SetDoneAsync(conn, level, target);
                return false;
            }
            if (done >= target)
            {
                if (s.DoneUntil is null) await SetDoneAsync(conn, level, done.Value);
                return false;
            }
            var (step, interval) = Step(level);
            var to = done.Value + step < target ? done.Value + step : target;
            // Snap to a bucket boundary in the site's time zone.
            to = await conn.ExecuteScalarAsync<DateTime>(
                $"SELECT GREATEST({BucketSql(level, "@to")}, @done + @interval::interval)", new { to, done, interval });
            if (to > target) to = target;
            await using var tx = await conn.BeginTransactionAsync(ct);
            var rows = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT ostrich.rollup_refresh(@level, @from, @to)", new { level, from = done, to }, tx,
                commandTimeout: 600, cancellationToken: ct));
            await conn.ExecuteAsync("UPDATE ostrich.rollup_state SET done_until = @to, updated_at = now(), last_error = NULL WHERE level = @level",
                new { level, to }, tx);
            await tx.CommitAsync(ct);
            logger.LogDebug("Rollup {Level} {From:u} to {To:u}: {Rows} rows", level, done, to, rows);
        }
        return true;
    }

    private static Task SetDoneAsync(NpgsqlConnection conn, string level, DateTime at) =>
        conn.ExecuteAsync("UPDATE ostrich.rollup_state SET done_until = @at, updated_at = now() WHERE level = @level", new { level, at });

    private sealed class DirtyHour
    {
        public DateTime Hour { get; set; }
        public int[] Tags { get; set; } = [];
        public DateTime ReadAt { get; set; }
    }

    private async Task<bool> RecalculateDirtyAsync(NpgsqlConnection conn, DateTime deadline, CancellationToken ct)
    {
        while (DateTime.UtcNow < deadline)
        {
            var hours = (await conn.QueryAsync<DirtyHour>(@"
                SELECT hour, array_agg(tag_id ORDER BY tag_id) AS tags, max(marked_at) AS read_at
                FROM (SELECT * FROM ostrich.rollup_dirty ORDER BY hour LIMIT 20000) d
                GROUP BY hour ORDER BY hour LIMIT 48")).ToList();
            if (hours.Count == 0) return false;
            var days = new Dictionary<DateTime, HashSet<int>>();
            foreach (var h in hours)
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                var end = h.Hour.AddHours(1);
                await conn.ExecuteAsync(new CommandDefinition(@"
                    SELECT CASE WHEN @end <= (SELECT done_until FROM ostrich.rollup_state WHERE level = '1m')
                                THEN ostrich.rollup_refresh('1m', @hour, @end, @tags) END,
                           CASE WHEN @end <= (SELECT done_until FROM ostrich.rollup_state WHERE level = '1h')
                                THEN ostrich.rollup_refresh('1h', @hour, @end, @tags) END",
                    new { hour = h.Hour, end, tags = h.Tags }, tx, commandTimeout: 600, cancellationToken: ct));
                await conn.ExecuteAsync(
                    "DELETE FROM ostrich.rollup_dirty WHERE hour = @hour AND tag_id = ANY(@tags) AND marked_at <= @readAt",
                    new { hour = h.Hour, tags = h.Tags, readAt = h.ReadAt }, tx);
                await conn.ExecuteAsync("SELECT ostrich.mark_calc_dirty(@tags, '1h', @hour, @end)",
                    new { hour = h.Hour, end, tags = h.Tags }, tx);
                await tx.CommitAsync(ct);
                var day = await conn.ExecuteScalarAsync<DateTime>($"SELECT {BucketSql("1d", "@hour")}", new { hour = h.Hour });
                if (!days.TryGetValue(day, out var set)) days[day] = set = [];
                set.UnionWith(h.Tags);
            }
            foreach (var (day, tags) in days)
            {
                await conn.ExecuteAsync(new CommandDefinition(@"
                    SELECT ostrich.rollup_refresh('1d', @day, x.day_end, @tags), ostrich.mark_calc_dirty(@tags, '1d', @day, x.day_end)
                    FROM (SELECT ((@day AT TIME ZONE ostrich.site_tz()) + interval '1 day') AT TIME ZONE ostrich.site_tz() AS day_end) x
                    WHERE x.day_end <= (SELECT done_until FROM ostrich.rollup_state WHERE level = '1d')",
                    new { day, tags = tags.ToArray() }, commandTimeout: 600, cancellationToken: ct));
            }
            logger.LogInformation("Recalculated rollups for {Hours} hour(s) with late or changed data", hours.Count);
        }
        return true;
    }

    // ---- Calculated tags ------------------------------------------------------------------------

    private sealed class CalcDirty
    {
        public long Id { get; set; }
        public int TagId { get; set; }
        public string Level { get; set; } = "";
        public DateTime FromTs { get; set; }
        public DateTime ToTs { get; set; }
    }

    /// <summary>
    /// Calculated tags follow their level: every bucket the level has finished is worked out from
    /// the inputs' reported rollups; ranges marked dirty (inputs recalculated or corrected, new
    /// formula version) are worked out again.
    /// </summary>
    private async Task<bool> CalculatedTagsAsync(NpgsqlConnection conn, DateTime deadline, CancellationToken ct)
    {
        var cat = await CalcCatalog.LoadAsync(conn);
        var behind = false;
        foreach (var level in new[] { "1h", "1d" })
        {
            while (DateTime.UtcNow < deadline)
            {
                var (done, calcDone) = await conn.QuerySingleAsync<(DateTime?, DateTime?)>(@"
                    SELECT (SELECT done_until FROM ostrich.rollup_state WHERE level = @level),
                           (SELECT done_until FROM ostrich.rollup_state WHERE level = 'calc_' || @level)", new { level });
                if (done is null) break;
                if (cat.Tags.Count == 0 || calcDone > done)
                {
                    // Nothing to calculate, or the level was rewound: follow it.
                    if (calcDone != done) await SetDoneAsync(conn, "calc_" + level, done.Value);
                    if (cat.Tags.Count == 0) break;
                    continue;
                }
                var from = calcDone ?? await conn.ExecuteScalarAsync<DateTime?>($"SELECT min(bucket) FROM ostrich.calc_{level}") ?? done.Value;
                if (from >= done) break;
                var to = from + (level == "1h" ? TimeSpan.FromDays(7) : TimeSpan.FromDays(370));
                if (to > done) to = done.Value;
                await using var tx = await conn.BeginTransactionAsync(ct);
                await cat.RefreshAsync(conn, tx, cat.Tags.Keys.ToList(), level, from, to, ct);
                await conn.ExecuteAsync("UPDATE ostrich.rollup_state SET done_until = @to, updated_at = now(), last_error = NULL WHERE level = @level",
                    new { level = "calc_" + level, to }, tx);
                await tx.CommitAsync(ct);
                behind = to < done;
            }
        }
        if (cat.Tags.Count == 0)
        {
            await conn.ExecuteAsync("DELETE FROM ostrich.calc_dirty");
            return behind;
        }
        // Dirty ranges, deepest tags last so they read fresh values.
        while (DateTime.UtcNow < deadline)
        {
            var dirty = (await conn.QueryAsync<CalcDirty>(
                "SELECT id, tag_id, level, from_ts, to_ts FROM ostrich.calc_dirty ORDER BY id LIMIT 200")).ToList();
            if (dirty.Count == 0) return behind;
            var limits = (await conn.QueryAsync<(string, DateTime?)>(
                "SELECT level, done_until FROM ostrich.rollup_state WHERE level IN ('calc_1h', 'calc_1d')")).ToDictionary(x => x.Item1[5..], x => x.Item2);
            foreach (var d in dirty.OrderBy(d => cat.Depth(d.TagId)).ThenBy(d => d.Id))
            {
                if (DateTime.UtcNow >= deadline) return true;
                var limit = limits.GetValueOrDefault(d.Level);
                var end = d.ToTs < limit ? d.ToTs : limit ?? d.FromTs;
                await using var tx = await conn.BeginTransactionAsync(ct);
                if (!cat.IsCalc(d.TagId) || d.FromTs >= end)
                {
                    // Beyond what is calculated yet (the job gets there on its own), or not a calculated tag.
                    await conn.ExecuteAsync("DELETE FROM ostrich.calc_dirty WHERE id = @id", new { d.Id }, tx);
                }
                else
                {
                    var chunkEnd = d.FromTs + (d.Level == "1h" ? TimeSpan.FromDays(31) : TimeSpan.FromDays(3700));
                    if (chunkEnd > end) chunkEnd = end;
                    await cat.RefreshAsync(conn, tx, [d.TagId], d.Level, d.FromTs, chunkEnd, ct);
                    if (chunkEnd >= end) await conn.ExecuteAsync("DELETE FROM ostrich.calc_dirty WHERE id = @id", new { d.Id }, tx);
                    else await conn.ExecuteAsync("UPDATE ostrich.calc_dirty SET from_ts = @chunkEnd WHERE id = @id", new { d.Id, chunkEnd }, tx);
                }
                await tx.CommitAsync(ct);
            }
            logger.LogDebug("Recalculated {Count} calculated-tag range(s)", dirty.Count);
        }
        return true;
    }

    private async Task TrySaveErrorAsync(string message)
    {
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync();
            await conn.ExecuteAsync("UPDATE ostrich.rollup_state SET last_error = @message, updated_at = now()", new { message });
        }
        catch
        {
            // The database is probably down; the error is in the log.
        }
    }
}
