using Ostrich.Core.Protocol;
using Npgsql;
using Ostrich.Server.Auth;
using Ostrich.Server.Data;

namespace Ostrich.Db.Tests;

public class ServerDataTests(DbFixture fixture) : IClassFixture<DbFixture>
{
    static ServerDataTests() => Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;

    private Ostrich.Server.Data.Db NewDb() => new(NpgsqlDataSource.Create(fixture.ConnectionString));

    [DbFact]
    public async Task UsersFirstAdminAndLastAdminGuard()
    {
        var users = new UserStore(NewDb());
        if (!await users.AnyUsersAsync()) await users.CreateFirstAdminAsync("admin", "Admin", "long-enough-pw");
        await Assert.ThrowsAsync<ValidationException>(() => users.CreateFirstAdminAsync("second", null, "long-enough-pw"));

        var admin = await users.VerifyAsync("ADMIN", "long-enough-pw");
        Assert.NotNull(admin);
        Assert.Null(await users.VerifyAsync("admin", "wrong-password"));

        admin!.Roles = [Roles.Viewer];
        await Assert.ThrowsAsync<ValidationException>(() => users.UpdateAsync("admin", admin));
        await Assert.ThrowsAsync<ValidationException>(() => users.CreateAsync("admin", new AppUser { Username = "x", Roles = [Roles.Viewer] }, "short"));

        using var conn = fixture.Open();
        using var cmd = new NpgsqlCommand("SELECT count(*) FROM ostrich.audit_log WHERE entity='app_user' AND (new_value ? 'password_hash' OR old_value ? 'password_hash')", conn);
        Assert.Equal(0L, cmd.ExecuteScalar());
    }

    [DbFact]
    public async Task TagCrudCsvRoundTripAndAudit()
    {
        var db = NewDb();
        var config = new ConfigRepository(db);
        await config.SaveCollectorAsync("tester", new Collector { Name = "C1", Host = "scada1" });
        var collector = (await config.GetCollectorsAsync()).Single(c => c.Name == "C1");
        await config.SaveSourceAsync("tester", new Source
        {
            Name = "OPC1", Kind = "opcua", CollectorId = collector.CollectorId, Endpoint = "opc.tcp://scada1:4840",
            OpcUa = new OpcUaSettings { Authentication = "Username", Username = "u", Password = "p" },
        });
        var source = (await config.GetSourcesAsync()).Single(s => s.Name == "OPC1");
        Assert.Equal("p", source.OpcUa.Password);

        // A blank password on edit keeps the stored one.
        source.OpcUa.Password = null;
        source.Endpoint = "opc.tcp://scada1:4841";
        await config.SaveSourceAsync("tester", source);
        Assert.Equal("p", (await config.GetSourcesAsync()).Single(s => s.Name == "OPC1").OpcUa.Password);

        var id = await config.SaveTagAsync("tester", new Tag
        {
            Name = "T1", SourceId = source.SourceId, SourceAddr = "ns=2;s=T1", SignalType = "process", SpanLo = 0, SpanHi = 100,
            CompMax = TimeSpan.FromMinutes(30),
        });
        var tag = await config.GetTagAsync(id);
        Assert.Equal(0.1, tag!.EffExcDev!.Value, 6);      // 0.1 % of a 100-unit span
        Assert.Equal(TimeSpan.FromMinutes(30), tag.EffCompMax);

        tag.Name = "T1-renamed";
        await config.SaveTagAsync("tester", tag);

        var csv = new TagCsv(db);
        var exported = await csv.ExportAsync();
        Assert.Contains("T1-renamed,,OPC1,ns=2;s=T1,double,process,,0,100,1000,,,,,,,,30 min", exported);

        var result = await csv.ImportAsync("tester", new StringReader(exported + "T2,New,OPC1,ns=2;s=T2,bool,digital,,,,1000,,,,,,,,,,false,Area1,true\n"));
        Assert.True(result.Ok, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Inserted);
        Assert.Equal(0, result.Updated);   // unchanged rows are left alone

        var bad = await csv.ImportAsync("tester", new StringReader("name,source,address\nT3,Missing,x\n"));
        Assert.False(bad.Ok);
        Assert.Contains("Line 2", bad.Errors[0]);

        using var conn = fixture.Open();
        using var cmd = new NpgsqlCommand("SELECT count(*) FROM ostrich.audit_log WHERE actor='tester' AND entity IN ('tag','source','collector')", conn);
        Assert.True((long)cmd.ExecuteScalar()! >= 5);
        using var alias = new NpgsqlCommand("SELECT tag_id FROM ostrich.tag_alias WHERE alias='T1'", conn);
        Assert.Equal(id, alias.ExecuteScalar());
    }
}
