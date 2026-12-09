using Npgsql;
using Ostrich.Migrator;

namespace Ostrich.Db.Tests;

public class SchemaTests(DbFixture db) : IClassFixture<DbFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private object? Scalar(string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = db.Open();
        using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar();
    }

    private void Exec(string sql) => Scalar(sql);

    private int CreateTag(string name, string signalType = "process", double spanLo = 0, double spanHi = 200)
    {
        Exec("INSERT INTO ostrich.source (name, kind) VALUES ('test', 'loadgen') ON CONFLICT (name) DO NOTHING");
        return Convert.ToInt32(Scalar(
            """
            INSERT INTO ostrich.tag (name, data_type, signal_type, source_id, source_addr, span_lo, span_hi)
            SELECT @n, 'double', @s, source_id, @n, @lo, @hi FROM ostrich.source WHERE name = 'test'
            RETURNING tag_id
            """,
            ("n", name), ("s", signalType), ("lo", spanLo), ("hi", spanHi)));
    }

    private void InsertValue(int tagId, DateTimeOffset ts, double value, bool onConflictDoNothing = false) =>
        Scalar(
            "INSERT INTO ostrich.tag_value (tag_id, ts, value_double, quality) VALUES (@t, @ts, @v, 0)" +
            (onConflictDoNothing ? " ON CONFLICT DO NOTHING" : ""),
            ("t", tagId), ("ts", ts), ("v", value));

    [DbFact]
    public void Migrations_leave_nothing_pending() =>
        Assert.Empty(DatabaseMigrator.PendingScripts(db.ConnectionString));

    [DbFact]
    public void Tag_value_is_a_hypertable_with_a_compression_policy()
    {
        Assert.Equal(1L, Scalar("SELECT count(*) FROM timescaledb_information.hypertables WHERE hypertable_schema = 'ostrich' AND hypertable_name = 'tag_value'"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM timescaledb_information.jobs WHERE hypertable_name = 'tag_value' AND proc_name = 'policy_compression'"));
    }

    [DbFact]
    public void Raw_values_cannot_be_updated_deleted_or_truncated()
    {
        var tag = CreateTag("ReadOnly.T1");
        InsertValue(tag, T0, 1.0);

        foreach (var sql in new[]
                 {
                     $"UPDATE ostrich.tag_value SET value_double = 2 WHERE tag_id = {tag}",
                     $"DELETE FROM ostrich.tag_value WHERE tag_id = {tag}",
                     "TRUNCATE ostrich.tag_value",
                 })
        {
            var ex = Assert.Throws<PostgresException>(() => Exec(sql));
            Assert.Contains("read-only", ex.MessageText);
        }

        Assert.Equal(1.0, Scalar($"SELECT value_double FROM ostrich.tag_value WHERE tag_id = {tag}"));
    }

    [DbFact]
    public void Replayed_values_are_ignored_by_on_conflict_do_nothing()
    {
        var tag = CreateTag("Replay.T1");
        InsertValue(tag, T0, 1.0);
        InsertValue(tag, T0, 99.0, onConflictDoNothing: true);

        Assert.Equal(1L, Scalar($"SELECT count(*) FROM ostrich.tag_value WHERE tag_id = {tag}"));
        Assert.Equal(1.0, Scalar($"SELECT value_double FROM ostrich.tag_value WHERE tag_id = {tag}"));
    }

    [DbFact]
    public void Compressed_values_read_back_exactly_and_accept_late_data()
    {
        var tag = CreateTag("Compress.T1");
        var values = Enumerable.Range(0, 600).Select(i => Math.Sin(i / 10.0) * 123.456789 + i * 1e-9).ToArray();
        for (int i = 0; i < values.Length; i++) InsertValue(tag, T0.AddSeconds(i), values[i]);

        Exec("SELECT compress_chunk(c, if_not_compressed => true) FROM show_chunks('ostrich.tag_value') c");
        Assert.True((long)Scalar("SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'tag_value' AND is_compressed")! > 0);

        // Lossless: every value comes back bit for bit.
        using (var conn = db.Open())
        using (var cmd = new NpgsqlCommand($"SELECT value_double FROM ostrich.tag_value WHERE tag_id = {tag} ORDER BY ts", conn))
        using (var reader = cmd.ExecuteReader())
        {
            int i = 0;
            while (reader.Read()) Assert.Equal(BitConverter.DoubleToInt64Bits(values[i++]), BitConverter.DoubleToInt64Bits(reader.GetDouble(0)));
            Assert.Equal(values.Length, i);
        }

        // A late value lands in the compressed chunk, and a replay of an existing one is ignored.
        InsertValue(tag, T0.AddSeconds(600), 42.0);
        InsertValue(tag, T0.AddSeconds(10), -1.0, onConflictDoNothing: true);
        Assert.Equal(601L, Scalar($"SELECT count(*) FROM ostrich.tag_value WHERE tag_id = {tag}"));
        Assert.Equal(values[10], Scalar($"SELECT value_double FROM ostrich.tag_value WHERE tag_id = {tag} AND ts = @ts", ("ts", T0.AddSeconds(10))));
    }

    [DbFact]
    public void Effective_filter_settings_inherit_from_the_signal_type()
    {
        CreateTag("Filters.Flow", "process", 0, 200);   // 0.1% / 0.2% of a 200 span
        CreateTag("Filters.Temp", "temperature");        // fixed 0.5 / 1.0 degC

        Assert.Equal(0.2, (double)Scalar("SELECT exc_dev FROM ostrich.tag_effective WHERE name = 'Filters.Flow'")!, 9);
        Assert.Equal(0.4, (double)Scalar("SELECT comp_dev FROM ostrich.tag_effective WHERE name = 'Filters.Flow'")!, 9);
        Assert.Equal(1.0, Scalar("SELECT comp_dev FROM ostrich.tag_effective WHERE name = 'Filters.Temp'"));

        Exec("UPDATE ostrich.tag SET comp_dev = 0.05 WHERE name = 'Filters.Flow'");
        Assert.Equal(0.05, Scalar("SELECT comp_dev FROM ostrich.tag_effective WHERE name = 'Filters.Flow'"));
    }

    [DbFact]
    public void Configuration_changes_are_audited_with_the_acting_user()
    {
        CreateTag("Audit.T1");
        using var conn = db.Open();
        using (var cmd = new NpgsqlCommand("SET ostrich.actor = 'engineer@site'; UPDATE ostrich.tag SET unit = 'm3/h' WHERE name = 'Audit.T1'", conn))
        {
            cmd.ExecuteNonQuery();
        }
        using var check = new NpgsqlCommand(
            "SELECT actor, old_value->>'unit', new_value->>'unit' FROM ostrich.audit_log WHERE entity = 'tag' AND action = 'UPDATE' ORDER BY audit_id DESC LIMIT 1", conn);
        using var r = check.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("engineer@site", r.GetString(0));
        Assert.True(r.IsDBNull(1));
        Assert.Equal("m3/h", r.GetString(2));
    }

    [DbFact]
    public void Quality_class_matches_the_opc_ua_severity_bits()
    {
        Assert.Equal("Good", Scalar("SELECT ostrich.quality_class(0)"));
        Assert.Equal("Uncertain", Scalar("SELECT ostrich.quality_class(1073741824)"));
        Assert.Equal("Bad", Scalar("SELECT ostrich.quality_class(-2144272384)")); // 0x80310000
    }
}
