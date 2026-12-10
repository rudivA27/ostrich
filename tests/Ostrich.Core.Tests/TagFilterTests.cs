using Ostrich.Core;
using Ostrich.Core.Filtering;

namespace Ostrich.Core.Tests;

public class TagFilterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    private static TagValue V(double seconds, double value, StatusCode q = default) =>
        TagValue.FromDouble(1, T0.AddSeconds(seconds), value, q);

    private static FilterSettings Analog(double exc = 0, double comp = 0.5, TimeSpan? compMax = null, TimeSpan? excMax = null) => new()
    {
        Mode = LogMode.Filtered, DataType = TagDataType.Double, ExcDev = exc, CompDev = comp, CompMax = compMax, ExcMax = excMax,
    };

    [Fact]
    public void FlatSignalStoresFirstValueThenHeartbeat()
    {
        var f = new TagFilter(1, Analog(compMax: TimeSpan.FromHours(1), excMax: TimeSpan.FromMinutes(10)));
        var outp = new List<TagValue>();
        for (var s = 0; s < 600; s++) f.Process(V(s, 5.0), outp);
        Assert.Single(outp);

        // OPC UA only reports changes, so a flat signal goes silent; heartbeats come from Tick.
        for (var m = 10; m <= 60; m += 10) f.Tick(T0.AddMinutes(m), outp);
        Assert.Equal(2, outp.Count);
        Assert.InRange(outp[1].Timestamp, T0.AddMinutes(40), T0.AddMinutes(60));
        Assert.Equal(5.0, outp[1].Double);
    }

    [Fact]
    public void StraightRampIsStoredAsItsEnds()
    {
        var f = new TagFilter(1, Analog(comp: 0.01));
        var outp = new List<TagValue>();
        for (var s = 0; s <= 1000; s++) f.Process(V(s, 2.0 * s), outp);
        Assert.Single(outp);
        f.Flush(outp);
        Assert.Equal(2, outp.Count);
        Assert.Equal(2000.0, outp[1].Double);
    }

    [Theory]
    [InlineData(0.0, 0.5, 1)]
    [InlineData(0.1, 0.2, 2)]
    [InlineData(0.0, 0.0, 3)]
    [InlineData(0.25, 1.0, 4)]
    public void StoredValuesReproduceEveryInputWithinTheDeadbands(double exc, double comp, int seed)
    {
        var rng = new Random(seed);
        var f = new TagFilter(1, Analog(exc, comp));
        var input = new List<TagValue>();
        var stored = new List<TagValue>();
        double x = 50;
        for (var s = 0; s < 20_000; s++)
        {
            x += rng.NextDouble() - 0.5 + (s % 2000 < 1000 ? 0.05 : -0.05);
            if (s % 500 == 0) x += 10; // steps
            var v = V(s + rng.NextDouble() * 0.5, Math.Round(x, 3));
            input.Add(v);
            f.Process(v, stored);
        }
        f.Flush(stored);

        if (comp >= 0.5) Assert.True(stored.Count < input.Count / 2, $"stored {stored.Count} of {input.Count}");
        for (var i = 1; i < stored.Count; i++) Assert.True(stored[i].Timestamp > stored[i - 1].Timestamp);

        // Linear interpolation between stored values must be within 2 x exc + comp of every input value
        // (values dropped by exception are within exc of a passed value, which compression keeps within comp).
        var tolerance = 2 * exc + comp + 1e-6;
        var j = 0;
        foreach (var v in input)
        {
            while (j < stored.Count - 2 && stored[j + 1].Timestamp <= v.Timestamp) j++;
            var a = stored[j];
            var b = stored[Math.Min(j + 1, stored.Count - 1)];
            double expected;
            if (v.Timestamp <= a.Timestamp || a.Timestamp == b.Timestamp) expected = a.Double!.Value;
            else
            {
                var frac = (v.Timestamp - a.Timestamp).TotalSeconds / (b.Timestamp - a.Timestamp).TotalSeconds;
                expected = a.Double!.Value + frac * (b.Double!.Value - a.Double!.Value);
            }
            Assert.True(Math.Abs(expected - v.Double!.Value) <= tolerance,
                $"at {v.Timestamp:O}: input {v.Double}, interpolated {expected}, tolerance {tolerance}");
        }
    }

    [Fact]
    public void ExceptionPassesTheValueBeforeAChange()
    {
        var f = new TagFilter(1, Analog(exc: 1, comp: 0));
        var outp = new List<TagValue>();
        f.Process(V(0, 10), outp);   // first: stored
        f.Process(V(1, 10.2), outp); // within exception
        f.Process(V(2, 10.4), outp); // within exception (held)
        f.Process(V(3, 20), outp);   // passes: 10.4 @2 passed first, then 20 held by compression
        f.Flush(outp);
        Assert.Equal([10.0, 10.4, 20.0], outp.Select(v => v.Double!.Value));
    }

    [Fact]
    public void QualityChangesAreAlwaysStored()
    {
        var f = new TagFilter(1, Analog(comp: 100));
        var outp = new List<TagValue>();
        f.Process(V(0, 1), outp);
        f.Process(V(1, 2), outp);
        f.Process(V(2, 2, StatusCode.Uncertain), outp);
        f.Process(V(3, 2, StatusCode.Uncertain), outp);
        f.Process(V(4, 3), outp);
        f.Process(V(5, 2, StatusCode.Uncertain), outp);
        f.Process(V(6, 2, StatusCode.Uncertain), outp); // repeated uncertain values are held, not all stored
        f.Process(V(7, 2, StatusCode.Uncertain), outp);
        f.Process(V(8, 4), outp);
        // 3 (uncertain) is stored as the value before the change back to good.
        Assert.Equal([0, 1, 2, 3, 4, 5, 7, 8], outp.Select(v => (int)(v.Timestamp - T0).TotalSeconds));
    }

    [Fact]
    public void DisconnectMarkerStoresHeldValueAndForcesNextValue()
    {
        var f = new TagFilter(1, Analog(comp: 100));
        var outp = new List<TagValue>();
        f.Process(V(0, 1), outp);
        f.Process(V(1, 2), outp);
        f.MarkNoData(T0.AddSeconds(5), StatusCode.BadNoCommunication, outp);
        f.MarkNoData(T0.AddSeconds(6), StatusCode.BadNoCommunication, outp); // no second marker
        f.Process(V(10, 2), outp);
        Assert.Equal(4, outp.Count);
        Assert.Equal(2.0, outp[1].Double);
        Assert.False(outp[2].HasValue);
        Assert.Equal(StatusCode.BadNoCommunication, outp[2].Quality);
        Assert.Equal(T0.AddSeconds(10), outp[3].Timestamp);
    }

    [Fact]
    public void BooleansAreStoredOnChangeWithHeartbeat()
    {
        var f = new TagFilter(1, new FilterSettings { Mode = LogMode.OnChange, DataType = TagDataType.Bool, CompMax = TimeSpan.FromHours(24) });
        var outp = new List<TagValue>();
        bool[] seq = [false, false, true, true, true, false, false];
        for (var i = 0; i < seq.Length; i++) f.Process(TagValue.FromBool(1, T0.AddSeconds(i), seq[i]), outp);
        Assert.Equal([false, true, false], outp.Select(v => v.Bool!.Value));
        f.Tick(T0.AddHours(23), outp);
        Assert.Equal(3, outp.Count);
        f.Tick(T0.AddHours(25), outp);
        Assert.Equal(4, outp.Count);
        Assert.False(outp[3].Bool);
    }

    [Fact]
    public void AllModeStoresEverything()
    {
        var f = new TagFilter(1, new FilterSettings { Mode = LogMode.All });
        var outp = new List<TagValue>();
        for (var i = 0; i < 10; i++) f.Process(V(i, 1), outp);
        Assert.Equal(10, outp.Count);
    }

    [Fact]
    public void OlderValuesArePassedThroughWithoutDisturbingTheFilter()
    {
        var f = new TagFilter(1, Analog(comp: 100));
        var outp = new List<TagValue>();
        f.Process(V(10, 1), outp);
        f.Process(V(5, 7), outp);   // late value: stored as is
        f.Process(V(10, 1), outp);  // duplicate: ignored
        Assert.Equal(2, outp.Count);
        Assert.Equal(7.0, outp[1].Double);
    }

    [Fact]
    public void ExcMaxPassesHeldValueSoItIsNotLost()
    {
        var f = new TagFilter(1, Analog(exc: 1, comp: 0, excMax: TimeSpan.FromMinutes(10), compMax: TimeSpan.FromHours(1)));
        var outp = new List<TagValue>();
        f.Process(V(0, 10), outp);
        f.Process(V(1, 10.5), outp); // held by exception
        f.Tick(T0.AddMinutes(10), outp); // 10.5 goes to compression (held there)
        f.Tick(T0.AddMinutes(20), outp); // repeat at 20 min: 10.5 is not on the line 10 -> 10.5, so 10.5 @1s is stored
        Assert.Equal([10.0, 10.5], outp.Select(v => v.Double!.Value));
    }
}
