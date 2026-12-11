using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ostrich.Core;
using Ostrich.Server.Collection;
using Ostrich.Server.Data;
using Ostrich.Server.Reporting;

namespace Ostrich.Db.Tests;

/// <summary>Rollups: calculation, the rollup job, late data, corrections and the reported layer.</summary>
public class RollupTests(DbFixture fixture) : IClassFixture<DbFixture>
{
    static RollupTests() => DefaultTypeMap.MatchNamesWithUnderscores = true;

    private static readonly DateTime T0 = new(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);

    private async Task<(int Flow, int Count, int Run)> SeedAsync(NpgsqlConnection c)
    {
        var existing = await c.ExecuteScalarAsync<int?>("SELECT tag_id FROM ostrich.tag WHERE name = 'R.Flow'");
        if (existing is { } f)
            return (f, await c.ExecuteScalarAsync<int>("SELECT tag_id FROM ostrich.tag WHERE name = 'R.Count'"),
                await c.ExecuteScalarAsync<int>("SELECT tag_id FROM ostrich.tag WHERE name = 'R.Run'"));
        await c.ExecuteAsync(@"
            UPDATE ostrich.instance_setting SET value = '""Africa/Johannesburg""' WHERE key = 'site.time_zone';
            UPDATE ostrich.instance_setting SET value = '""06:00""' WHERE key = 'site.production_day_start';
            INSERT INTO ostrich.source (name, kind) VALUES ('R', 'loadgen');
            INSERT INTO ostrich.tag (name, data_type, signal_type, unit, source_id, source_addr)
              SELECT 'R.Flow', 'double', 'process', 'm3/h', source_id, 'f' FROM ostrich.source WHERE name = 'R';
            INSERT INTO ostrich.tag (name, data_type, signal_type, unit, source_id, source_addr, is_counter)
              SELECT 'R.Count', 'double', 'counter', 't', source_id, 'c', true FROM ostrich.source WHERE name = 'R';
            INSERT INTO ostrich.tag (name, data_type, signal_type, source_id, source_addr)
              SELECT 'R.Run', 'bool', 'digital', source_id, 'r' FROM ostrich.source WHERE name = 'R';");
        var ids = (await c.QueryAsync<int>("SELECT tag_id FROM ostrich.tag WHERE name IN ('R.Flow','R.Count','R.Run') ORDER BY name")).ToList();
        var (count, flow, run) = (ids[0], ids[1], ids[2]);
        // Flow ramps 0 -> 100 m3/h over the first hour, holds 100 for an hour, then a communication
        // gap of an hour, then 50 m3/h.
        await c.ExecuteAsync(@"
            INSERT INTO ostrich.tag_value (tag_id, ts, value_double, quality) VALUES
              (@flow, @t0, 0, 0), (@flow, @t0 + interval '1 hour', 100, 0), (@flow, @t0 + interval '1 hour 59 min', 100, 0),
              (@flow, @t0 + interval '2 hours', NULL, -2145648640), (@flow, @t0 + interval '3 hours', 50, 0), (@flow, @t0 + interval '4 hours', 50, 0);
            INSERT INTO ostrich.tag_value (tag_id, ts, value_double, quality) VALUES
              (@count, @t0, 10, 0), (@count, @t0 + interval '30 min', 20, 0), (@count, @t0 + interval '90 min', 5, 0), (@count, @t0 + interval '150 min', 15, 0);
            INSERT INTO ostrich.tag_value (tag_id, ts, value_bool, quality) VALUES
              (@run, @t0, false, 0), (@run, @t0 + interval '15 min', true, 0), (@run, @t0 + interval '45 min', false, 0);",
            new { flow, count, run, t0 = T0 });
        return (flow, count, run);
    }

    private sealed class Row
    {
        public int TagId { get; set; }
        public DateTime Bucket { get; set; }
        public double? Avg { get; set; }
        public double? Min { get; set; }
        public double? Max { get; set; }
        public double? Total { get; set; }
        public int Count { get; set; }
        public double GoodSeconds { get; set; }
    }

    [DbFact]
    public async Task TimeWeightedAveragesTotalsAndCounterResets()
    {
        await using var c = new NpgsqlConnection(fixture.ConnectionString);
        await c.OpenAsync();
        var (flow, count, run) = await SeedAsync(c);
        var rows = (await c.QueryAsync<Row>(
            "SELECT * FROM ostrich.calc_rollup(@ids, @from, @to, interval '1 hour', 'UTC', interval '0', @to)",
            new { ids = new[] { flow, count, run }, from = T0, to = T0.AddHours(4) })).ToList();

        Row R(int tag, int hour) => rows.Single(r => r.TagId == tag && r.Bucket == T0.AddHours(hour));
        // Linear ramp: average 50, total 50 m3; held at 100; no good data in the gap.
        Assert.Equal(50, R(flow, 0).Avg!.Value, 6);
        Assert.Equal(50, R(flow, 0).Total!.Value, 6);
        Assert.Equal(100, R(flow, 1).Avg!.Value, 6);
        Assert.Null(R(flow, 2).Avg);
        Assert.Equal(0, R(flow, 2).GoodSeconds);
        Assert.Equal(50, R(flow, 3).Avg!.Value, 6);
        // Counter: +10, then a reset to 5 counts as 5, then +10.
        Assert.Equal([10.0, 5.0, 10.0, 0.0], [R(count, 0).Total!.Value, R(count, 1).Total!.Value, R(count, 2).Total!.Value, R(count, 3).Total!.Value]);
        // Boolean: on for 30 of 60 minutes.
        Assert.Equal(0.5, R(run, 0).Avg!.Value, 6);
        Assert.Null(R(run, 0).Total);

        // A production day (06:00 Johannesburg = 04:00 UTC) holds the whole 4 hours.
        var day = await c.QuerySingleAsync<Row>(
            "SELECT * FROM ostrich.calc_rollup(@ids, @from, @to, interval '1 day', 'Africa/Johannesburg', interval '6 hours', @to)",
            new { ids = new[] { flow }, from = T0, to = T0.AddHours(4) });
        Assert.Equal(T0.AddDays(-1).AddHours(4), day.Bucket);
        Assert.Equal(200, day.Total!.Value, 6);
        Assert.Equal(200.0 / 3, day.Avg!.Value, 6);

        // Totalise and aggregate by name.
        Assert.Equal(25, await c.ExecuteScalarAsync<double>("SELECT ostrich.totalise('R.Count', @a, @b)", new { a = T0, b = T0.AddHours(4) }), 6);
        Assert.Equal(12.5, await c.ExecuteScalarAsync<double>("SELECT ostrich.totalise('R.Flow', @a, @b)", new { a = T0, b = T0.AddMinutes(30) }), 6);
        var interp = await c.ExecuteScalarAsync<double>("SELECT value FROM ostrich.snapshot(ARRAY['R.Flow'], @at)", new { at = T0.AddMinutes(30) });
        Assert.Equal(50, interp, 6);
    }

    [DbFact]
    public async Task JobCatchesUpLateDataRecalculatesAndCorrectionsSurvive()
    {
        var ds = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using (var c = await ds.OpenConnectionAsync()) await SeedAsync(c);
        int flow;
        await using (var c = await ds.OpenConnectionAsync()) flow = await c.ExecuteScalarAsync<int>("SELECT tag_id FROM ostrich.tag WHERE name = 'R.Flow'");

        var job = new RollupService(ds, NullLogger<RollupService>.Instance);
        while (await job.RunOnceAsync(TimeSpan.FromSeconds(30))) { }
        var reports = new ReportRepository(new Ostrich.Server.Data.Db(ds));
        var status = await reports.GetStatusAsync();
        Assert.All(status.Levels, l => Assert.True(l.DoneUntil > DateTime.UtcNow.AddDays(-2), $"{l.Level} done until {l.DoneUntil}"));

        var hours = await reports.GetRowsAsync([flow], "1h", T0, T0.AddHours(4), includeOpen: false);
        Assert.Equal(50, hours.Single(h => h.Bucket == T0).Total!.Value, 6);

        // A Rollup editor corrects hour 1 (100 -> 90 m3): the day total follows.
        var dayStart = T0.AddDays(-1).AddHours(4);
        var day = (await reports.GetRowsAsync([flow], "1d", dayStart, dayStart.AddDays(1), includeOpen: false)).Single();
        Assert.Equal(200, day.Total!.Value, 6);
        await reports.AddEditAsync("editor", flow, "1h", T0.AddHours(1), "total", 90, "edit", "meter drift");
        day = (await reports.GetRowsAsync([flow], "1d", dayStart, dayStart.AddDays(1), includeOpen: false)).Single();
        Assert.Equal(190, day.Total!.Value, 6);
        Assert.True(day.IsEdited);
        Assert.Equal(200, day.CalcTotal!.Value, 6);
        // A correction of the day itself wins over corrected hours.
        await reports.AddEditAsync("editor", flow, "1d", day.Bucket, "total", 180, "edit", "reconciled with weighbridge");
        day = (await reports.GetRowsAsync([flow], "1d", dayStart, dayStart.AddDays(1), includeOpen: false)).Single();
        Assert.Equal(180, day.Total!.Value, 6);

        // History cannot be rewritten, even with direct SQL.
        await using (var c = await ds.OpenConnectionAsync())
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("UPDATE ostrich.rollup_edit SET value = 1"));
            Assert.Contains("append-only", ex.MessageText);
            await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("DELETE FROM ostrich.rollup_edit"));
        }
        await Assert.ThrowsAsync<ValidationException>(() => reports.AddEditAsync("editor", flow, "1h", T0, "total", 1, "edit", ""));

        // Late data (a collector's buffer replays a value inside hour 0): the hour is recalculated,
        // the correction on hour 1 stays, and it shows up for review if its calculation changed.
        var writer = new ValueWriter(ds, NullLogger<ValueWriter>.Instance);
        await writer.WriteAsync([TagValue.FromDouble(flow, new DateTimeOffset(T0.AddMinutes(59)), 0.0)], default);
        await using (var c = await ds.OpenConnectionAsync())
            Assert.True(await c.ExecuteScalarAsync<long>("SELECT count(*) FROM ostrich.rollup_dirty WHERE tag_id = @flow", new { flow }) > 0);
        while (await job.RunOnceAsync(TimeSpan.FromSeconds(30))) { }
        hours = await reports.GetRowsAsync([flow], "1h", T0, T0.AddHours(4), includeOpen: false);
        var h0 = hours.Single(h => h.Bucket == T0);
        Assert.True(h0.Total < 50, $"hour 0 total {h0.Total} should drop after the late 0 value");
        var h1 = hours.Single(h => h.Bucket == T0.AddHours(1));
        Assert.Equal(90, h1.Total!.Value, 6);
        Assert.True(h1.IsEdited);
        // The day's calculated total changed under its correction: it is listed for review. The hour
        // correction is not, as hour 1 itself did not change.
        var review = await reports.GetReviewAsync();
        var item = Assert.Single(review, r => r.TagId == flow);
        Assert.Equal(("1d", dayStart, 200.0), (item.Level, item.Bucket, item.CalcValueThen!.Value));
        Assert.True(item.CalcValueNow < 200);
        // Keeping the correction clears the review.
        await reports.AddEditAsync("editor", flow, "1d", item.Bucket, item.Field, item.Value, "confirm", "still right");
        Assert.DoesNotContain(await reports.GetReviewAsync(), r => r.TagId == flow);
        // Reverting goes back to the calculated value.
        await reports.AddEditAsync("editor", flow, "1h", T0.AddHours(1), "total", null, "revert", "not needed");
        hours = await reports.GetRowsAsync([flow], "1h", T0, T0.AddHours(4), includeOpen: false);
        Assert.False(hours.Single(h => h.Bucket == T0.AddHours(1)).IsEdited);
        Assert.Equal(2, (await reports.GetVersionsAsync(flow, "1h", T0.AddHours(1))).Count); // edit + revert
    }

    [DbFact]
    public async Task SqlLoginsAreReadOnlyAndFollowTheUser()
    {
        var ds = NpgsqlDataSource.Create(fixture.ConnectionString);
        await using var c = await ds.OpenConnectionAsync();
        var name = "sqltest" + Guid.NewGuid().ToString("N")[..8];
        var id = await c.ExecuteScalarAsync<int>(
            "INSERT INTO ostrich.app_user (username, password_hash, roles) VALUES (@name, 'x', '{Analyst}') RETURNING user_id", new { name });
        var login = await c.ExecuteScalarAsync<string>("SELECT ostrich.set_sql_password(@id, 'a-long-password')", new { id });
        Assert.Equal(name, login);
        // Personal logins join ostrich_sql_login, the only group pg_hba.conf lets in from other PCs.
        Assert.True(await c.ExecuteScalarAsync<bool>("SELECT pg_has_role(@login, 'ostrich_sql_login', 'MEMBER')", new { login }));
        Assert.False(await c.ExecuteScalarAsync<bool>(
            "SELECT bool_or(pg_has_role(r.oid, 'ostrich_sql_login', 'MEMBER')) FROM pg_roles r WHERE r.rolname IN ('ostrich_service', 'ostrich_admin')"));
        var cs = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Username = login, Password = "a-long-password", Pooling = false };
        await using (var analyst = new NpgsqlConnection(cs.ConnectionString))
        {
            await analyst.OpenAsync();
            Assert.Equal(0, await analyst.ExecuteScalarAsync<long>("SELECT count(*) FROM v_report_1d WHERE false"));
            Assert.Equal(0, await analyst.ExecuteScalarAsync<long>("SELECT count(*) FROM v_trend WHERE tag = 'none' AND t_stamp > now()"));
            await Assert.ThrowsAsync<PostgresException>(() => analyst.ExecuteAsync("INSERT INTO ostrich.tag_alias VALUES ('x', 1)"));
            await Assert.ThrowsAsync<PostgresException>(() => analyst.ExecuteAsync("SELECT * FROM ostrich.app_user"));
        }
        // Losing the Analyst role turns the login off.
        await c.ExecuteAsync("UPDATE ostrich.app_user SET roles = '{Viewer}' WHERE user_id = @id", new { id });
        Assert.False(await c.ExecuteScalarAsync<bool>("SELECT rolcanlogin FROM pg_roles WHERE rolname = @login", new { login }));
        await c.ExecuteAsync("DELETE FROM ostrich.app_user WHERE user_id = @id", new { id });
        await c.ExecuteAsync($"DROP OWNED BY \"{login}\"; DROP ROLE \"{login}\"");
    }
}
