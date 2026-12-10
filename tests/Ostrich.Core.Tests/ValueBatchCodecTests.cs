using Ostrich.Core;
using Ostrich.Core.Protocol;

namespace Ostrich.Core.Tests;

public class ValueBatchCodecTests
{
    [Fact]
    public void RoundTripsEveryValueKind()
    {
        var t = new DateTimeOffset(2026, 12, 10, 8, 30, 15, 123, TimeSpan.Zero).AddTicks(4560);
        List<TagValue> values =
        [
            TagValue.FromDouble(1, t, 3.25) with { ServerTimestamp = t.AddMilliseconds(5) },
            TagValue.FromLong(2, t, long.MinValue + 1),
            TagValue.FromBool(3, t, true, StatusCode.Uncertain),
            TagValue.FromText(4, t, "Batch 42 · ü"),
            TagValue.NoValue(5, t, StatusCode.BadNoCommunication),
            TagValue.FromDouble(6, t, double.NaN),
        ];
        var bytes = ValueBatchCodec.Encode(values);
        Assert.Equal(values.Count, ValueBatchCodec.PeekCount(bytes));
        var back = ValueBatchCodec.Decode(bytes);
        Assert.Equal(values.Count, back.Count);
        for (var i = 0; i < values.Count; i++)
        {
            Assert.Equal(values[i].TagId, back[i].TagId);
            Assert.Equal(values[i].Timestamp, back[i].Timestamp); // microsecond precision
            Assert.True(values[i].SameValueAs(back[i]));
            Assert.Equal(values[i].ServerTimestamp, back[i].ServerTimestamp);
        }
    }

    [Fact]
    public void RejectsTruncatedData()
    {
        var bytes = ValueBatchCodec.Encode([TagValue.FromDouble(1, DateTimeOffset.UtcNow, 1)]);
        Assert.Throws<InvalidDataException>(() => ValueBatchCodec.Decode(bytes.AsSpan(0, bytes.Length - 2)));
        Assert.Throws<InvalidDataException>(() => ValueBatchCodec.Decode("nope0000"u8));
    }
}
