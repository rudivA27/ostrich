using System.Buffers.Binary;
using System.Text;

namespace Ostrich.Core.Protocol;

/// <summary>
/// Compact binary format for batches of values, used between collector and server and in the
/// collector's disk buffer. Little-endian:
/// <c>"OSV1" | int32 count | rows</c>, each row
/// <c>int32 tagId | int64 ts (µs since 1970 UTC) | byte flags | value | uint32 quality | [int64 serverTs]</c>.
/// Flags: bits 0-2 value kind (0 none, 1 double, 2 long, 3 bool, 4 text), bit 3 server timestamp present.
/// </summary>
public static class ValueBatchCodec
{
    public const string ContentType = "application/x-ostrich-values";
    private static readonly byte[] Magic = "OSV1"u8.ToArray();
    private const byte KindNone = 0, KindDouble = 1, KindLong = 2, KindBool = 3, KindText = 4, HasServerTs = 8;

    public static void Write(Stream stream, IReadOnlyList<TagValue> values)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(values.Count);
        foreach (var v in values)
        {
            w.Write(v.TagId);
            w.Write(ToMicros(v.Timestamp));
            byte kind = v.Text is not null ? KindText : v.Double is not null ? KindDouble : v.Long is not null ? KindLong : v.Bool is not null ? KindBool : KindNone;
            w.Write((byte)(kind | (v.ServerTimestamp is null ? 0 : HasServerTs)));
            switch (kind)
            {
                case KindDouble: w.Write(v.Double!.Value); break;
                case KindLong: w.Write(v.Long!.Value); break;
                case KindBool: w.Write(v.Bool!.Value); break;
                case KindText: w.Write(v.Text!); break; // 7-bit length-prefixed UTF-8
            }
            w.Write(v.Quality.Code);
            if (v.ServerTimestamp is { } st) w.Write(ToMicros(st));
        }
    }

    public static byte[] Encode(IReadOnlyList<TagValue> values)
    {
        using var ms = new MemoryStream(16 + values.Count * 26);
        Write(ms, values);
        return ms.ToArray();
    }

    public static List<TagValue> Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        try
        {
            var magic = r.ReadBytes(4);
            if (!magic.AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Not an Ostrich value batch.");
            var count = r.ReadInt32();
            if (count < 0 || count > 10_000_000) throw new InvalidDataException($"Bad row count {count}.");
            var list = new List<TagValue>(count);
            for (var i = 0; i < count; i++)
            {
                var tagId = r.ReadInt32();
                var ts = FromMicros(r.ReadInt64());
                var flags = r.ReadByte();
                double? d = null; long? l = null; bool? b = null; string? t = null;
                switch (flags & 7)
                {
                    case KindNone: break;
                    case KindDouble: d = r.ReadDouble(); break;
                    case KindLong: l = r.ReadInt64(); break;
                    case KindBool: b = r.ReadBoolean(); break;
                    case KindText: t = r.ReadString(); break;
                    default: throw new InvalidDataException($"Bad value kind {flags & 7}.");
                }
                var q = new StatusCode(r.ReadUInt32());
                DateTimeOffset? st = (flags & HasServerTs) != 0 ? FromMicros(r.ReadInt64()) : null;
                list.Add(new TagValue(tagId, ts, d, l, b, q, st, t));
            }
            return list;
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("Value batch is truncated.", e);
        }
    }

    public static List<TagValue> Decode(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return Read(ms);
    }

    /// <summary>Row count from the header, without decoding the rows.</summary>
    public static int PeekCount(ReadOnlySpan<byte> header) =>
        header.Length >= 8 && header[..4].SequenceEqual(Magic) ? BinaryPrimitives.ReadInt32LittleEndian(header[4..8]) : -1;

    private static long ToMicros(DateTimeOffset t) => (t.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;

    private static DateTimeOffset FromMicros(long us) => new(DateTimeOffset.UnixEpoch.UtcTicks + us * 10, TimeSpan.Zero);
}
