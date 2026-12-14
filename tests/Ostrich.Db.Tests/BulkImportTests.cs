using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ostrich.Core.Protocol;
using Ostrich.Server.Collection;
using Ostrich.Server.Data;
using Xunit.Abstractions;

namespace Ostrich.Db.Tests;

/// <summary>A site with ~40,000 tags adds them from the browse page in one go.</summary>
public class BulkImportTests(DbFixture fixture, ITestOutputHelper output) : IClassFixture<DbFixture>
{
    static BulkImportTests() => Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;

    [DbFact]
    public async Task AddsFortyThousandTagsInOneImport()
    {
        var db = new Ostrich.Server.Data.Db(NpgsqlDataSource.Create(fixture.ConnectionString));
        var config = new ConfigRepository(db);
        var registry = new CollectorRegistry(db, NullLogger<CollectorRegistry>.Instance);
        await config.SaveCollectorAsync("eng", new Collector { Name = "IGN01" });
        var collectorId = (await config.GetCollectorsAsync()).Single(c => c.Name == "IGN01").CollectorId;
        await config.SaveSourceAsync("eng", new Source
        {
            Name = "Ignition bulk", Kind = "opcua", CollectorId = collectorId, Endpoint = "opc.tcp://ign01:62541",
            OpcUa = new OpcUaSettings { SecurityMode = "None", SecurityPolicy = "None" },
        });
        var sourceId = (await config.GetSourcesAsync()).Single(s => s.Name == "Ignition bulk").SourceId;

        List<Tag> Make(int from, int count) => Enumerable.Range(from, count).Select(i => i % 4 == 0
            ? new Tag { Name = $"Bulk.Run{i:D5}", DataType = "bool", SignalType = "digital", SourceAddr = $"ns=2;s=[default]Bulk/Run{i:D5}" }
            : new Tag { Name = $"Bulk.Analog{i:D5}", DataType = "double", SignalType = "analog", SpanLo = 0, SpanHi = 100, Unit = "%",
                        SourceAddr = $"ns=2;s=[default]Bulk/Analog{i:D5}", ExcMax = i % 7 == 0 ? TimeSpan.FromMinutes(5) : null }).ToList();

        var reported = new List<int>();
        var sw = Stopwatch.StartNew();
        var (added, skipped) = await config.ImportTagsAsync("eng", sourceId, Make(1, 40_000), reported.Add);
        output.WriteLine($"40,000 tags added in {sw.Elapsed.TotalSeconds:F1} s");
        Assert.Equal((40_000, 0), (added, skipped));
        Assert.Equal(40_000, reported[^1]);
        Assert.True(reported.Count >= 40, "progress is reported per batch");

        // Adding an overlapping selection skips what is already there and renames clashes.
        var again = Make(39_001, 2_000);
        again[0].SourceAddr = "ns=2;s=[default]Other/Analog39001";
        (added, skipped) = await config.ImportTagsAsync("eng", sourceId, again);
        Assert.Equal((1_001, 999), (added, skipped));
        Assert.Contains(again, t => t.Name == "Bulk.Analog39001_2" && t.TagId > 0);

        var cfg = await registry.BuildConfigAsync(collectorId);
        var tags = Assert.Single(cfg.Sources).Tags;
        Assert.Equal(41_001, tags.Count);
        Assert.Equal(TimeSpan.FromMinutes(5), tags.Single(t => t.Name == "Bulk.Analog00007").Filter.ExcMax);
        Assert.Equal(41_001, await new NpgsqlConnection(fixture.ConnectionString).ExecuteScalarCountAsync());
    }
}

file static class Count
{
    public static async Task<long> ExecuteScalarCountAsync(this NpgsqlConnection c)
    {
        await using (c)
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM ostrich.audit_log WHERE entity='tag' AND action='INSERT'", c);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
    }
}
