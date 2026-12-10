using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Ostrich.Backup;

namespace Ostrich.Db.Tests;

/// <summary>
/// Runs only when OSTRICH_TEST_PGBIN points at the PostgreSQL 17 bin folder of the test server
/// (same machine) and OSTRICH_TEST_SERVER is a superuser: full + incremental backup, verify,
/// combine and a test restore that starts a second PostgreSQL on a spare port.
/// </summary>
public sealed class BackupFactAttribute : FactAttribute
{
    public BackupFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DbFixture.ServerVariable)) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OSTRICH_TEST_PGBIN")))
            Skip = "Set OSTRICH_TEST_SERVER and OSTRICH_TEST_PGBIN to run backup tests.";
    }
}

public class BackupTests(DbFixture fixture) : IClassFixture<DbFixture>
{
    [BackupFact]
    public async Task FullIncrementalVerifyAndTestRestore()
    {
        var server = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        await using (var c = new NpgsqlConnection(fixture.ConnectionString))
        {
            await c.OpenAsync();
            foreach (var sql in new[]
            {
                "DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ostrich_backup_test') THEN CREATE ROLE ostrich_backup_test LOGIN REPLICATION PASSWORD 'backup-test-pw'; END IF; END $$",
                "GRANT pg_read_all_data TO ostrich_backup_test",
                "ALTER SYSTEM SET summarize_wal = on",
                "SELECT pg_reload_conf()",
            })
            {
                await using var cmd = new NpgsqlCommand(sql, c);
                await cmd.ExecuteNonQueryAsync();
            }
        }
        await Task.Delay(2000); // WAL summarizer starts
        var options = new BackupOptions
        {
            PgBin = Environment.GetEnvironmentVariable("OSTRICH_TEST_PGBIN")!,
            PgHost = server.Host ?? "localhost",
            PgPort = server.Port,
            ReplicationUser = "ostrich_backup_test",
            ReplicationPassword = "backup-test-pw",
            TestRestoreDir = Path.Combine(Path.GetTempPath(), "ostrich-restore-" + Guid.NewGuid().ToString("N")[..8]),
        };
        var target = Path.Combine(Path.GetTempPath(), "ostrich-backup-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var engine = new BackupEngine(options, NullLogger.Instance);
            var full = await engine.TakeAsync(target, "full", default);
            Assert.True(full.Ok, full.Message);
            await using (var c = new NpgsqlConnection(fixture.ConnectionString))
            {
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(@"
                    INSERT INTO ostrich.source (name, kind) VALUES ('B', 'loadgen');
                    INSERT INTO ostrich.tag (name, data_type, signal_type, source_id, source_addr)
                      SELECT 'B.After', 'double', 'process', source_id, 'x' FROM ostrich.source WHERE name = 'B';", c);
                await cmd.ExecuteNonQueryAsync();
            }
            var inc = await engine.TakeAsync(target, "incremental", default);
            Assert.True(inc.Ok, inc.Message);
            Assert.Equal("incremental", inc.Backup!.Kind);
            Assert.Equal(full.Backup!.Label, inc.Backup.Parent);
            var store = new BackupStore(target);
            Assert.Equal(2, store.Chain(inc.Backup).Count);

            var test = await engine.TestRestoreAsync(target, server.Database!, default);
            Assert.True(test.Ok, test.Message);
            Assert.Contains("1 tags", test.Message);
        }
        finally
        {
            BackupStore.TryDelete(target);
            BackupStore.TryDelete(options.TestRestoreDir!);
        }
    }

    [Fact]
    public void WalArchiveSpoolShipAndRestoreRoundTrip()
    {
        var root = Path.Combine(Path.GetTempPath(), "ostrich-wal-" + Guid.NewGuid().ToString("N")[..8]);
        var spool = Path.Combine(root, "spool");
        var target = Path.Combine(root, "target");
        var src = Path.Combine(root, "pg_wal");
        Directory.CreateDirectory(src);
        try
        {
            var seg = "000000010000000000000003";
            var data = new byte[16 << 20];
            new Random(1).NextBytes(data.AsSpan(0, 4096));
            File.WriteAllBytes(Path.Combine(src, seg), data);

            // Backups off: nothing kept, PostgreSQL told it is fine.
            Directory.CreateDirectory(spool);
            Assert.Equal(0, WalArchive.Archive(Path.Combine(src, seg), seg, spool));
            Assert.False(File.Exists(Path.Combine(spool, seg)));

            new ArchiveConfig { Enabled = true, MinFreeBytes = 0 }.Write(spool);
            Assert.Equal(0, WalArchive.Archive(Path.Combine(src, seg), seg, spool));
            Assert.Equal(0, WalArchive.Archive(Path.Combine(src, seg), seg, spool)); // retry of the same file
            var ship = WalArchive.Ship(spool, target, default);
            Assert.Null(ship.Error);
            Assert.Equal(1, ship.Files);
            Assert.Equal(0, ship.SpoolFiles);
            var gz = new FileInfo(Path.Combine(target, "wal", seg + ".gz"));
            Assert.True(gz.Exists && gz.Length < 1 << 20, "mostly-empty WAL compresses well");

            var restored = Path.Combine(root, "restored");
            Assert.Equal(0, WalArchive.Restore(seg, restored, target, spool));
            Assert.Equal(data, File.ReadAllBytes(restored));
            Assert.Equal(1, WalArchive.Restore("000000010000000000000099", restored + "2", target, spool));

            // Spool full: WAL is dropped (PostgreSQL must not fill its disk) and the chain is marked broken.
            new ArchiveConfig { Enabled = true, SpoolLimitBytes = 1024, MinFreeBytes = 0 }.Write(spool);
            Assert.Equal(0, WalArchive.Archive(Path.Combine(src, seg), "000000010000000000000004", spool));
            Assert.True(File.Exists(Path.Combine(spool, WalArchive.ChainBrokenFile)));
            Assert.True(WalArchive.Ship(spool, target, default).ChainBroken);

            Assert.Equal(1, WalArchive.Prune(target, "000000010000000000000004"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
