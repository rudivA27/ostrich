using Ostrich.Server.Auth;
using Ostrich.Server.Data;

namespace Ostrich.Core.Tests;

public class DurationTests
{
    [Theory]
    [InlineData("30 s", 30)]
    [InlineData("10 min", 600)]
    [InlineData("1 h", 3600)]
    [InlineData("24 hours", 86400)]
    [InlineData("01:00:00", 3600)]
    [InlineData("1.5h", 5400)]
    public void Parses(string text, double seconds)
    {
        Assert.True(Duration.TryParse(text, out var v));
        Assert.Equal(TimeSpan.FromSeconds(seconds), v);
    }

    [Fact]
    public void BlankIsNull()
    {
        Assert.True(Duration.TryParse("  ", out var v));
        Assert.Null(v);
    }

    [Fact]
    public void RejectsNonsense() => Assert.False(Duration.TryParse("soon", out _));

    [Theory]
    [InlineData(600, "10 min")]
    [InlineData(3600, "1 h")]
    [InlineData(86400, "1 d")]
    [InlineData(90, "90 s")]
    [InlineData(0, "0 s")]
    public void FormatsRoundTrip(double seconds, string text)
    {
        Assert.Equal(text, Duration.Format(TimeSpan.FromSeconds(seconds)));
        Assert.True(Duration.TryParse(text, out var back));
        Assert.Equal(TimeSpan.FromSeconds(seconds), back);
    }
}

public class RoleTests
{
    [Fact]
    public void AdministratorIncludesEveryRole() =>
        Assert.Equal(Roles.All.ToHashSet(), Roles.Expand([Roles.Administrator]).ToHashSet());

    [Fact]
    public void EngineerDoesNotIncludeRollupEditing()
    {
        var r = Roles.Expand([Roles.Engineer]);
        Assert.Contains(Roles.Viewer, r);
        Assert.Contains(Roles.Analyst, r);
        Assert.DoesNotContain(Roles.RollupEditor, r);
        Assert.DoesNotContain(Roles.Administrator, r);
    }
}

public class CsvParseTests
{
    [Fact]
    public void HandlesQuotesCommasAndNewlines()
    {
        var rows = TagCsv.Parse(new StringReader("name,description\r\nA,\"Flow, main \"\"FT1\"\"\"\nB,\"two\nlines\"\n"));
        Assert.Equal(3, rows.Count);
        Assert.Equal("Flow, main \"FT1\"", rows[1][1]);
        Assert.Equal("two\nlines", rows[2][1]);
    }

    [Fact]
    public void AcceptsSemicolonsAndBom()
    {
        var rows = TagCsv.Parse(new StringReader("﻿name;source;address\nA;S;ns=2;s=x\n"));
        Assert.Equal(["name", "source", "address"], rows[0]);
        Assert.Equal("A", rows[1][0]);
    }

    [Fact]
    public void AuditDiffShowsChangedFieldsOnly()
    {
        var d = AuditDiff.Changes("""{"name":"A","unit":"m","updated_at":"x"}""", """{"name":"A","unit":"m3","updated_at":"y"}""").ToList();
        Assert.Single(d);
        Assert.Equal(("unit", "m → m3"), d[0]);
    }
}
