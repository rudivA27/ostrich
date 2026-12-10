using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ostrich.Server.Data;
using Ostrich.Server.Reporting;

namespace Ostrich.Db.Tests;

/// <summary>Formula parsing and evaluation (no database).</summary>
public class FormulaTests
{
    private static double? Eval(string f, Dictionary<string, double?> values, double hours = 1) =>
        Formula.Parse(f).Evaluate((tag, field) => values.GetValueOrDefault(field is null ? tag : $"{tag}.{field}"), hours);

    [Fact]
    public void ParsesAndEvaluates()
    {
        var v = new Dictionary<string, double?> { ["A"] = 10, ["B.x"] = 5, ["B"] = 4, ["K.max"] = 7, ["Line 2.Tonnes"] = 3 };
        Assert.Equal(14, Eval("[A] + [B]", v));
        Assert.Equal(2.5, Eval("[A] / [B]", v));
        Assert.Equal(7, Eval("[K].max", v));
        Assert.Equal(13, Eval("[A] + [Line 2.Tonnes]", v));
        Assert.Equal(5, Eval("[A] / hours", v, 2));
        Assert.Equal(-6, Eval("-[A] + [B]", v));
        Assert.Equal(1024, Eval("2^[A]", v));
        Assert.Equal(1, Eval("if([A] > [B] and not [B] = 0, 1, 2)", v));
        Assert.Equal(3.33, Eval("round([A] / 3, 2)", v));
        Assert.Equal(4, Eval("min([A], [B], 99)", v));
        Assert.Equal(10, Eval("[A] + nz([Missing])", v));
        Assert.Null(Eval("[A] + [Missing]", v));
        Assert.Null(Eval("[A] / ([B] - 4)", v));
        Assert.Equal(1.5e3, Eval("1.5e3", v));
        Assert.Equal(["A", "b"], Formula.Parse("[A] * [b] + [a]").TagNames);
    }

    [Theory]
    [InlineData("[A] +", "ends too early")]
    [InlineData("A + 1", "square brackets")]
    [InlineData("[A].median", "Unknown field")]
    [InlineData("[A] + (1", "Expected ')'")]
    [InlineData("abs(1, 2)", "takes 1")]
    [InlineData("[A]; DROP TABLE x", "Unexpected ';'")]
    [InlineData("1,5 + [A]", "Unexpected ','")]
    public void RejectsBadFormulas(string formula, string message)
    {
        var ex = Assert.Throws<FormatException>(() => Formula.Parse(formula));
        Assert.Contains(message, ex.Message);
    }
}

/// <summary>Calculated tags: stored hourly/daily values, chaining, corrections of inputs, versions.</summary>
public class CalcTagTests(DbFixture fixture) : IClassFixture<DbFixture>
{
    static CalcTagTests() => DefaultTypeMap.MatchNamesWithUnderscores = true;

    private static readonly DateTime T0 = new(2026, 4, 6, 0, 0, 0, DateTimeKind.Utc);

    [DbFact]
    public async Task CalculatedTagsFollowInputsCorrectionsAndVersions()
    {
        var ds = NpgsqlDataSource.Create(fixture.ConnectionString);
        var db = new Ostrich.Server.Data.Db(ds);
        var reports = new ReportRepository(db);
        var calc = new CalcTagRepository(db, reports);
        int a, b, e;
        await using (var c = await ds.OpenConnectionAsync())
        {
            await c.ExecuteAsync(@"
                INSERT INTO ostrich.source (name, kind) VALUES ('C', 'loadgen');
                INSERT INTO ostrich.tag (name, data_type, signal_type, unit, source_id, source_addr, is_counter)
                  SELECT n, 'double', 'counter', u, source_id, n, true FROM ostrich.source,
                         (VALUES ('C.TonnesA', 't'), ('C.TonnesB', 't'), ('C.Energy', 'kWh')) v(n, u) WHERE name = 'C';");
            a = await c.ExecuteScalarAsync<int>("SELECT tag_id FROM ostrich.tag WHERE name = 'C.TonnesA'");
            b = await c.ExecuteScalarAsync<int>("SELECT tag_id FROM ostrich.tag WHERE name = 'C.TonnesB'");
            e = await c.ExecuteScalarAsync<int>("SELECT tag_id FROM ostrich.tag WHERE name = 'C.Energy'");
            // Six hours of counters with different rates.
            await c.ExecuteAsync(@"
                INSERT INTO ostrich.tag_value (tag_id, ts, value_double, quality)
                SELECT t, @t0 + make_interval(mins => m), m * r, 0
                FROM (VALUES (@a, 0.2), (@b, 0.1), (@e, 3.0)) v(t, r), generate_series(0, 360, 10) m",
                new { t0 = T0, a, b, e });
        }
        var job = new RollupService(ds, NullLogger<RollupService>.Instance);
        while (await job.RunOnceAsync(TimeSpan.FromSeconds(30))) { }

        // Bad formulas are refused with a readable message.
        var bad = await Assert.ThrowsAsync<ValidationException>(() => calc.CreateAsync("eng", "C.Bad", null, "t", null, "[C.TonnesA] + [Nope]", "total", ""));
        Assert.Contains("[Nope]", bad.Message);

        var sum = await calc.CreateAsync("eng", "C.Tonnes", "A + B", "t", null, "[C.TonnesA] + [C.TonnesB]", "total", "");
        var kwhPerT = await calc.CreateAsync("eng", "C.kWhPerTonne", null, "kWh/t", null, "[C.Energy] / [C.Tonnes]", "value", "");
        var twice = await calc.CreateAsync("eng", "C.Double", null, "t", null, "[C.Tonnes] * 2", "total", "");
        await Assert.ThrowsAsync<ValidationException>(() => calc.AddVersionAsync("eng", sum, "[C.Double] + 1", "total", null, "loop"));
        while (await job.RunOnceAsync(TimeSpan.FromSeconds(30))) { }

        var hours = await reports.GetRowsAsync([a, b, e, sum, kwhPerT, twice], "1h", T0, T0.AddHours(6), includeOpen: false);
        double? H(int tag, int h, string f) => hours.SingleOrDefault(r => r.TagId == tag && r.Bucket == T0.AddHours(h))?.Get(f);
        for (var h = 0; h < 6; h++)
        {
            var tonnes = H(a, h, "total")!.Value + H(b, h, "total")!.Value;
            Assert.Equal(tonnes, H(sum, h, "total")!.Value, 6);
            Assert.Equal(tonnes * 2, H(twice, h, "total")!.Value, 6);
            Assert.Equal(H(e, h, "total")!.Value / tonnes, H(kwhPerT, h, "avg")!.Value, 6);
        }
        Assert.Equal(18, H(sum, 1, "total")!.Value, 6); // 60 min x (0.2 + 0.1) t/min

        // The day (and any longer period) is worked out from totals, not as an average of hourly ratios.
        var day = await reports.GetRowsAsync([a, b, e, sum, kwhPerT], "1d", T0.AddDays(-1), T0.AddDays(1), includeOpen: false);
        double D(int tag, DateTime bucket, string f) => day.Single(r => r.TagId == tag && r.Bucket == bucket).Get(f)!.Value;
        foreach (var d in day.Where(r => r.TagId == kwhPerT))
        {
            Assert.Equal(D(a, d.Bucket, "total") + D(b, d.Bucket, "total"), D(sum, d.Bucket, "total"), 6);
            Assert.Equal(D(e, d.Bucket, "total") / D(sum, d.Bucket, "total"), d.Avg!.Value, 6);
        }
        Assert.Contains(day, r => r.TagId == kwhPerT);
        var (cat, inputs) = await reports.GetCalcInputsAsync([kwhPerT], "1h", T0, T0.AddHours(6));
        var combined = cat.Combine(kwhPerT, hours.Where(r => r.TagId == kwhPerT).ToList(), inputs)!;
        Assert.Equal(10.0, combined.Avg!.Value, 6); // 3 kWh/min over 0.3 t/min

        // Correcting an input hour recalculates the tags that read it, all the way up.
        await reports.AddEditAsync("editor", a, "1h", T0.AddHours(1), "total", 100, "edit", "weighbridge");
        while (await job.RunOnceAsync(TimeSpan.FromSeconds(30))) { }
        hours = await reports.GetRowsAsync([a, b, e, sum, kwhPerT, twice], "1h", T0, T0.AddHours(6), includeOpen: false);
        Assert.Equal(100 + H(b, 1, "total")!.Value, H(sum, 1, "total")!.Value, 6);
        Assert.Equal(2 * (100 + H(b, 1, "total")!.Value), H(twice, 1, "total")!.Value, 6);

        // A new version from hour 3 on: earlier hours keep the old formula.
        await calc.AddVersionAsync("eng", sum, "[C.TonnesA]", "total", T0.AddHours(3), "Line B moved to another plant");
        var versionNumbers = (await calc.GetVersionsAsync(sum)).Select(v => v.Version).ToArray();
        Assert.Equal(new[] { 2, 1 }, versionNumbers);
        while (await job.RunOnceAsync(TimeSpan.FromSeconds(30))) { }
        hours = await reports.GetRowsAsync([a, b, sum], "1h", T0, T0.AddHours(6), includeOpen: false);
        Assert.Equal(H(a, 2, "total")!.Value + H(b, 2, "total")!.Value, H(sum, 2, "total")!.Value, 6);
        Assert.Equal(H(a, 4, "total")!.Value, H(sum, 4, "total")!.Value, 6);

        // Formula history is append-only; calculated tags are never touched by raw rollups.
        await using (var c = await ds.OpenConnectionAsync())
        {
            await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("UPDATE ostrich.tag_formula SET formula = '[x]'"));
            var before = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM ostrich.calc_1h WHERE tag_id = @sum", new { sum });
            await c.ExecuteAsync("SELECT ostrich.rollup_refresh('1h', @f, @t)", new { f = T0, t = T0.AddHours(6) });
            Assert.Equal(before, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM ostrich.calc_1h WHERE tag_id = @sum", new { sum }));
            // And SQL users see them like any tag.
            Assert.Equal(6, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM ostrich.report(ARRAY['C.kWhPerTonne'], @f, @t, '1h')",
                new { f = T0, t = T0.AddHours(6) }));
        }

        // Preview works out a formula without saving it.
        var preview = await calc.PreviewAsync("[C.TonnesA] * 1000", "total", "1h", T0, T0.AddHours(6), null);
        Assert.Equal(H(a, 4, "total")!.Value * 1000, preview.Single(p => p.Bucket == T0.AddHours(4)).Value!.Value, 6);
    }
}
