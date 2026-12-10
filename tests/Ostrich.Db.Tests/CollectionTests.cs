using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ostrich.Core;
using Ostrich.Core.Filtering;
using Ostrich.Core.Protocol;
using Ostrich.Server.Collection;
using Ostrich.Server.Data;

namespace Ostrich.Db.Tests;

public class CollectionTests(DbFixture fixture) : IClassFixture<DbFixture>
{
    static CollectionTests() => Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;

    private NpgsqlDataSource Ds() => NpgsqlDataSource.Create(fixture.ConnectionString);

    [DbFact]
    public async Task EnrolApproveConfigIngestAndTrend()
    {
        var ds = Ds();
        var db = new Ostrich.Server.Data.Db(ds);
        var registry = new CollectorRegistry(db, NullLogger<CollectorRegistry>.Instance);
        var config = new ConfigRepository(db);

        // Pre-created collector entry is taken over by a collector enrolling with the same name.
        await config.SaveCollectorAsync("eng", new Collector { Name = "SCADA01" });
        var preId = (await config.GetCollectorsAsync()).Single().CollectorId;
        var enrol = await registry.EnrolAsync(new EnrolRequest("scada01", "WINCC01", "0.2.0"), "10.0.0.5");
        Assert.Equal(preId, enrol.CollectorId);
        await Assert.ThrowsAsync<EnrolConflictException>(() => registry.EnrolAsync(new EnrolRequest("SCADA01", "X", "0.2.0"), null));

        var creds = $"{enrol.CollectorId}.{enrol.Key}";
        Assert.Equal(CollectorRegistry.AuthResult.NotApproved, (await registry.AuthenticateAsync(creds)).Result);
        Assert.Equal(CollectorRegistry.AuthResult.Unknown, (await registry.AuthenticateAsync($"{enrol.CollectorId}.wrong")).Result);
        await registry.SetStateAsync("eng", enrol.CollectorId, "approved");
        Assert.Equal(CollectorRegistry.AuthResult.Ok, (await registry.AuthenticateAsync(creds)).Result);

        await config.SaveSourceAsync("eng", new Source
        {
            Name = "WinCC", Kind = "opcua", CollectorId = enrol.CollectorId, Endpoint = "opc.tcp://wincc01:4862",
            OpcUa = new OpcUaSettings { SecurityMode = "None", SecurityPolicy = "None" },
        });
        var sourceId = (await config.GetSourcesAsync()).Single().SourceId;
        var (added, skipped) = await config.ImportTagsAsync("eng", sourceId,
        [
            new Tag { Name = "Level", DataType = "double", SignalType = "process", SpanLo = 0, SpanHi = 200, SourceAddr = "ns=2;s=Level" },
            new Tag { Name = "Running", DataType = "bool", SignalType = "digital", SourceAddr = "ns=2;s=Running" },
            new Tag { Name = "Batch", DataType = "string", SignalType = "setpoint", SourceAddr = "ns=2;s=Batch" },
            new Tag { Name = "Level", DataType = "double", SignalType = "process", SourceAddr = "ns=2;s=Level" },
        ]);
        Assert.Equal((3, 1), (added, skipped));

        var cfg = await registry.BuildConfigAsync(enrol.CollectorId);
        var tags = Assert.Single(cfg.Sources).Tags;
        Assert.Equal(3, tags.Count);
        var level = tags.Single(t => t.Name == "Level");
        Assert.Equal(LogMode.Filtered, level.Filter.Mode);
        Assert.Equal(0.2, level.Filter.ExcDev, 6);   // 0.1 % of 200
        Assert.Equal(0.4, level.Filter.CompDev, 6);  // 0.2 % of 200
        Assert.Equal(TimeSpan.FromHours(1), level.Filter.CompMax);
        Assert.Equal(LogMode.OnChange, tags.Single(t => t.Name == "Running").Filter.Mode);

        // The revision only moves when something really changes.
        var rev = await registry.RevisionAsync();
        Assert.Equal(cfg.Revision, rev);
        await config.SetTagsEnabledAsync("eng", [level.TagId], true); // already enabled: no change
        Assert.Equal(rev, await registry.RevisionAsync());
        await config.TrustCertificateAsync("eng", sourceId, "abcdef", true);
        Assert.True(await registry.RevisionAsync() > rev);
        Assert.Equal(["ABCDEF"], (await registry.BuildConfigAsync(enrol.CollectorId)).Sources[0].OpcUa.TrustedCertificates);

        // Ingest: numbers and texts, replays ignored.
        var writer = new ValueWriter(ds, NullLogger<ValueWriter>.Instance);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        var batch = new List<TagValue>();
        for (var i = 0; i < 100; i++) batch.Add(TagValue.FromDouble(level.TagId, t0.AddSeconds(i), i) with { ServerTimestamp = t0.AddSeconds(i) });
        batch.Add(TagValue.FromBool(tags.Single(t => t.Name == "Running").TagId, t0, true));
        batch.Add(TagValue.FromText(tags.Single(t => t.Name == "Batch").TagId, t0, "B-1"));
        batch.Add(TagValue.NoValue(level.TagId, t0.AddSeconds(100), StatusCode.BadNoCommunication));
        var decoded = ValueBatchCodec.Decode(ValueBatchCodec.Encode(batch));
        Assert.Equal(batch.Count, await writer.WriteAsync(decoded, CancellationToken.None));
        Assert.Equal(0, await writer.WriteAsync(decoded, CancellationToken.None));

        var history = new HistoryRepository(db);
        var last = await history.GetLastValuesAsync(tags.Select(t => t.TagId).ToList());
        Assert.Equal(StatusCode.BadNoCommunication, last[level.TagId].Status);
        Assert.Equal("B-1", last[tags.Single(t => t.Name == "Batch").TagId].ValueText);

        var raw = await history.GetTrendAsync([level.TagId], t0.UtcDateTime.AddSeconds(-1), DateTime.UtcNow, 1000);
        Assert.Equal(101, Assert.Single(raw).Points.Count);
        Assert.Null(raw[0].Points[^1].V); // the no-communication marker ends the line: not extended
        var reduced = await history.GetTrendAsync([level.TagId], t0.UtcDateTime.AddSeconds(-1), DateTime.UtcNow, 100);
        Assert.True(reduced[0].Decimated);
        Assert.InRange(reduced[0].Points.Count, 4, 110);
        Assert.Equal(99.0, reduced[0].Points.Max(p => p.V));

        // Status reports round-trip to the Collectors page.
        await registry.SaveStatusAsync(enrol.CollectorId, new CollectorStatusReport
        {
            State = "running", Version = "0.2.0", ValuesPerSec = 12.5,
            Sources = [new SourceStatus { SourceId = sourceId, Name = "WinCC", State = "connected", Tags = 3 }],
        });
        var c = (await config.GetCollectorsAsync()).Single();
        Assert.Equal("approved", c.Approval);
        Assert.Equal("connected", Assert.Single(c.Details.Sources).State);

        // Reset key: the next enrolment under this name is accepted (pending again).
        await registry.ResetKeyAsync("eng", enrol.CollectorId);
        Assert.Equal(CollectorRegistry.AuthResult.Unknown, (await registry.AuthenticateAsync(creds)).Result);
        Assert.Equal(enrol.CollectorId, (await registry.EnrolAsync(new EnrolRequest("SCADA01", "WINCC01", "0.2.0"), null)).CollectorId);
    }
}
