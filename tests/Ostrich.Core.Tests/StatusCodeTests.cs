using Ostrich.Core;

namespace Ostrich.Core.Tests;

public class StatusCodeTests
{
    [Theory]
    [InlineData(0x00000000u, QualityClass.Good)]
    [InlineData(0x00960000u, QualityClass.Good)]       // Good_LocalOverride-style subcodes
    [InlineData(0x40000000u, QualityClass.Uncertain)]
    [InlineData(0x408F0000u, QualityClass.Uncertain)]
    [InlineData(0x80000000u, QualityClass.Bad)]
    [InlineData(0x80310000u, QualityClass.Bad)]        // Bad_NoCommunication
    [InlineData(0xC0000000u, QualityClass.Bad)]
    public void Class_comes_from_the_top_two_bits(uint code, QualityClass expected) =>
        Assert.Equal(expected, new StatusCode(code).Class);

    [Theory]
    [InlineData(0x00000000u)]
    [InlineData(0x40000000u)]
    [InlineData(0x80310000u)]
    [InlineData(0xFFFFFFFFu)]
    public void Database_round_trip_keeps_every_bit(uint code)
    {
        var original = new StatusCode(code);
        Assert.Equal(original, StatusCode.FromDatabase(original.ToDatabase()));
    }
}
