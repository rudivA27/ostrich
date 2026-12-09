using Npgsql;
using NpgsqlTypes;
using Ostrich.Core;

namespace Ostrich.LoadGen;

public enum LoadTagKind { Analog, Counter, Digital }

public sealed record LoadTag(int TagId, LoadTagKind Kind, double Offset, double Amplitude, double PeriodSeconds, double Phase, double Noise);

/// <summary>Creates (once) and loads the synthetic tags used by the load test.</summary>
public static class TagSet
{
    public const string SourceName = "loadgen";
    private const string Prefix = "LoadGen.";

    public static async Task<IReadOnlyList<LoadTag>> EnsureAsync(Options o, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(o.Connection);
        await conn.OpenAsync(ct);

        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO ostrich.source (name, kind) VALUES (@n, 'loadgen') ON CONFLICT (name) DO NOTHING", conn))
        {
            cmd.Parameters.AddWithValue("n", SourceName);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        int sourceId;
        await using (var cmd = new NpgsqlCommand("SELECT source_id FROM ostrich.source WHERE name = @n", conn))
        {
            cmd.Parameters.AddWithValue("n", SourceName);
            sourceId = (int)(await cmd.ExecuteScalarAsync(ct))!;
        }

        var wanted = Enumerable.Range(0, o.Tags).Select(i => Describe(o, i)).ToList();
        var existing = new HashSet<string>();
        await using (var cmd = new NpgsqlCommand("SELECT name FROM ostrich.tag WHERE source_id = @s", conn))
        {
            cmd.Parameters.AddWithValue("s", sourceId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) existing.Add(r.GetString(0));
        }

        var missing = wanted.Where(w => !existing.Contains(w.Name)).ToList();
        if (missing.Count > 0)
        {
            Console.WriteLine($"Creating {missing.Count:N0} load-test tags...");
            await using var import = await conn.BeginBinaryImportAsync(
                "COPY ostrich.tag (name, data_type, signal_type, unit, span_lo, span_hi, source_id, source_addr, is_counter, area) FROM STDIN (FORMAT BINARY)", ct);
            foreach (var m in missing)
            {
                await import.StartRowAsync(ct);
                await import.WriteAsync(m.Name, NpgsqlDbType.Text, ct);
                await import.WriteAsync(m.DataType, NpgsqlDbType.Text, ct);
                await import.WriteAsync(m.SignalType, NpgsqlDbType.Text, ct);
                await import.WriteAsync(m.Unit, NpgsqlDbType.Text, ct);
                await import.WriteAsync(0.0, NpgsqlDbType.Double, ct);
                await import.WriteAsync(m.SpanHi, NpgsqlDbType.Double, ct);
                await import.WriteAsync(sourceId, NpgsqlDbType.Integer, ct);
                await import.WriteAsync(m.Name, NpgsqlDbType.Text, ct);
                await import.WriteAsync(m.Kind == LoadTagKind.Counter, NpgsqlDbType.Boolean, ct);
                await import.WriteAsync($"LoadGen/Area{m.Index / 1000:D3}", NpgsqlDbType.Text, ct);
            }
            await import.CompleteAsync(ct);
        }

        var ids = new Dictionary<string, int>(o.Tags);
        await using (var cmd = new NpgsqlCommand("SELECT name, tag_id FROM ostrich.tag WHERE source_id = @s", conn))
        {
            cmd.Parameters.AddWithValue("s", sourceId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) ids[r.GetString(0)] = r.GetInt32(1);
        }

        var rng = new Random(12345);
        return wanted.Select(w => new LoadTag(
            ids[w.Name], w.Kind,
            Offset: rng.NextDouble() * w.SpanHi * 0.5,
            Amplitude: rng.NextDouble() * w.SpanHi * 0.25,
            PeriodSeconds: 60 + rng.NextDouble() * 3540,
            Phase: rng.NextDouble() * Math.Tau,
            Noise: w.SpanHi * 0.001)).ToList();
    }

    private sealed record Description(int Index, string Name, LoadTagKind Kind, string DataType, string SignalType, string? Unit, double SpanHi);

    private static Description Describe(Options o, int i)
    {
        if (i < o.AnalogTags)
        {
            return (i % 3) switch
            {
                0 => new(i, $"{Prefix}A{i:D6}.Temp", LoadTagKind.Analog, "double", "temperature", "degC", 150),
                1 => new(i, $"{Prefix}A{i:D6}.Flow", LoadTagKind.Analog, "double", "process", "m3/h", 500),
                _ => new(i, $"{Prefix}A{i:D6}.Valve", LoadTagKind.Analog, "double", "position", "%", 100),
            };
        }
        if (i < o.AnalogTags + o.CounterTags)
        {
            return new(i, $"{Prefix}C{i:D6}.Total", LoadTagKind.Counter, "long", "counter", "units", 1e9);
        }
        return new(i, $"{Prefix}D{i:D6}.Running", LoadTagKind.Digital, "bool", "digital", null, 1);
    }

    /// <summary>Generates this tag's value for a given second, or null if nothing is stored this second.</summary>
    public static TagValue? Sample(LoadTag t, long unixSecond, double storeRatio, Random rng, DateTimeOffset ts)
    {
        switch (t.Kind)
        {
            case LoadTagKind.Analog:
                if (rng.NextDouble() >= storeRatio) return null;
                var v = t.Offset + t.Amplitude * Math.Sin(Math.Tau * unixSecond / t.PeriodSeconds + t.Phase) + (rng.NextDouble() - 0.5) * t.Noise;
                return TagValue.FromDouble(t.TagId, ts, v, StatusCode.Good);
            case LoadTagKind.Counter:
                if (rng.NextDouble() >= storeRatio) return null;
                return TagValue.FromLong(t.TagId, ts, unixSecond * 3 + t.TagId, StatusCode.Good);
            default:
                if (rng.NextDouble() >= Options.DigitalChangesPerSecond) return null;
                return TagValue.FromBool(t.TagId, ts, (unixSecond / 600 + t.TagId) % 2 == 0, StatusCode.Good);
        }
    }
}
