using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ostrich.Backup;

public sealed record BackupOutcome(bool Ok, string Message, BackupInfo? Backup = null);

/// <summary>
/// Takes, verifies, restores and test-restores PostgreSQL base backups with the PostgreSQL 17
/// tools: pg_basebackup (full and --incremental), pg_verifybackup, pg_combinebackup.
/// </summary>
public sealed class BackupEngine(BackupOptions options, ILogger logger)
{
    private readonly PgTools _pg = new(options);
    private static readonly TimeSpan LongTimeout = TimeSpan.FromHours(24);

    public async Task<BackupOutcome> TakeAsync(string target, string kind, CancellationToken ct)
    {
        var store = new BackupStore(target);
        Directory.CreateDirectory(store.BaseDir);
        BackupInfo? parent = null;
        if (kind == "incremental")
        {
            parent = store.List().LastOrDefault();
            if (parent is null)
            {
                kind = "full";
                logger.LogInformation("No earlier backup in {Target}: taking a full backup", target);
            }
        }
        var started = DateTime.UtcNow;
        var label = BackupStore.NewLabel(kind, started);
        var dir = Path.Combine(store.BaseDir, label + ".partial");
        BackupStore.TryDelete(dir);
        var args = new List<string>(_pg.ConnectionArgs())
        {
            "-D", dir, "-Fp", "-Xs", "-c", "fast", "-l", $"ostrich {label}", "--no-password",
        };
        if (parent is not null) args.Add($"--incremental={Path.Combine(parent.Path, "backup_manifest")}");
        logger.LogInformation("Starting {Kind} backup {Label}{Parent}", kind, label, parent is null ? "" : $" on top of {parent.Label}");
        var sw = Stopwatch.StartNew();
        var r = await _pg.RunAsync("pg_basebackup", args, LongTimeout, ct);
        if (!r.Ok)
        {
            BackupStore.TryDelete(dir);
            if (parent is not null && (r.Output.Contains("summar", StringComparison.OrdinalIgnoreCase) || r.Output.Contains("incremental", StringComparison.OrdinalIgnoreCase)))
            {
                logger.LogWarning("Incremental backup not possible ({Error}); taking a full backup instead", r.Output);
                return await TakeAsync(target, "full", ct);
            }
            return new BackupOutcome(false, "pg_basebackup failed: " + r.Output);
        }
        var verify = await _pg.RunAsync("pg_verifybackup", ["-q", dir], TimeSpan.FromHours(6), ct);
        if (!verify.Ok)
        {
            BackupStore.TryDelete(dir);
            return new BackupOutcome(false, "pg_verifybackup found a problem; the backup was discarded: " + verify.Output);
        }
        var info = new BackupInfo
        {
            Label = label,
            Kind = kind,
            Parent = parent?.Label,
            StartedAt = started,
            FinishedAt = DateTime.UtcNow,
            StartWal = BackupStore.ReadStartWal(dir),
            Bytes = BackupStore.DirectorySize(dir),
            Verified = true,
            Host = Environment.MachineName,
        };
        var final = Path.Combine(store.BaseDir, label);
        Directory.Move(dir, final);
        info.Path = final;
        store.Save(info);
        logger.LogInformation("Backup {Label} done: {Bytes:N0} bytes in {Seconds:N0} s, verified", label, info.Bytes, sw.Elapsed.TotalSeconds);
        return new BackupOutcome(true, $"{(kind == "full" ? "Full" : "Incremental")} backup {label}: {Format(info.Bytes)} in {sw.Elapsed:hh\\:mm\\:ss}, verified.", info);
    }

    /// <summary>
    /// Rebuilds a data directory from a backup chain and prepares point-in-time recovery from the
    /// archived WAL: to <paramref name="targetTime"/>, or to the end of the archive.
    /// </summary>
    public async Task<BackupOutcome> PrepareRestoreAsync(string target, string? label, DateTime? targetTime, string dataDir,
        string? restoreCommand, CancellationToken ct)
    {
        var store = new BackupStore(target);
        var all = store.List();
        if (all.Count == 0) return new BackupOutcome(false, $"No backups in {target}.");
        BackupInfo last;
        if (label is not null)
            last = all.FirstOrDefault(b => b.Label == label) ?? throw new InvalidOperationException($"No backup labelled {label}.");
        else if (targetTime is { } t)
            last = all.LastOrDefault(b => b.FinishedAt <= t) ?? throw new InvalidOperationException($"No backup finished before {t:u}.");
        else last = all[^1];
        var chain = store.Chain(last);
        if (Directory.Exists(dataDir) && Directory.EnumerateFileSystemEntries(dataDir).Any())
            return new BackupOutcome(false, $"{dataDir} is not empty. Restore into a new, empty folder.");
        if (chain.Count == 1)
        {
            CopyDirectory(chain[0].Path, dataDir);
        }
        else
        {
            var args = new List<string> { "-o", dataDir };
            args.AddRange(chain.Select(b => b.Path));
            var r = await _pg.RunAsync("pg_combinebackup", args, LongTimeout, ct);
            if (!r.Ok) return new BackupOutcome(false, "pg_combinebackup failed: " + r.Output);
        }
        File.Delete(Path.Combine(dataDir, BackupStore.InfoFile));
        restoreCommand ??= $"\"{Environment.ProcessPath}\" restore-wal \"%f\" \"%p\" \"{target}\"";
        var conf = new List<string>
        {
            "",
            $"# Added by ostrich-backup restore at {DateTime.UtcNow:u} from {string.Join(" + ", chain.Select(b => b.Label))}",
            $"restore_command = '{restoreCommand.Replace("'", "''")}'",
            "recovery_target_action = 'promote'",
            // The restored server must not overwrite the archive of the original one.
            "archive_mode = 'off'",
        };
        if (targetTime is { } tt)
        {
            conf.Add($"recovery_target_time = '{tt.ToUniversalTime():yyyy-MM-dd HH:mm:ss.ffffff}+00'");
            conf.Add("recovery_target_inclusive = true");
        }
        File.AppendAllLines(Path.Combine(dataDir, "postgresql.auto.conf"), conf);
        await File.WriteAllTextAsync(Path.Combine(dataDir, "recovery.signal"), "", ct);
        return new BackupOutcome(true, $"Restored {string.Join(" + ", chain.Select(b => b.Label))} into {dataDir}; recovery {(targetTime is null ? "to the end of the archived WAL" : $"to {targetTime:u}")} runs when PostgreSQL starts.", last);
    }

    /// <summary>
    /// Proves the newest backup works: rebuilds it in a temporary folder, starts PostgreSQL on a
    /// spare port, replays the archived WAL, checks the Ostrich tables, then removes it all.
    /// </summary>
    public async Task<BackupOutcome> TestRestoreAsync(string target, string database, CancellationToken ct)
    {
        var store = new BackupStore(target);
        var last = store.List().LastOrDefault();
        if (last is null) return new BackupOutcome(false, "There is no backup to test yet.");
        var root = options.TestRestoreDir ?? Path.Combine(BackupOptions.DataDirectory, "restore-test");
        var dataDir = Path.Combine(root, "data");
        BackupStore.TryDelete(root);
        Directory.CreateDirectory(root);
        var need = store.Chain(last).Sum(b => b.Bytes) * 11 / 10;
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace;
        if (free < need)
            return new BackupOutcome(false, $"Not enough free disk for a test restore in {root}: {Format(free)} free, about {Format(need)} needed. Set TestRestoreDir in {BackupOptions.OptionsPath}.");
        var sw = Stopwatch.StartNew();
        var started = false;
        try
        {
            var prep = await PrepareRestoreAsync(target, last.Label, null, dataDir, null, ct);
            if (!prep.Ok) return prep;
            if (!OperatingSystem.IsWindows())
            {
                // PostgreSQL refuses group/world-readable data directories on Unix.
                File.SetUnixFileMode(dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var log = Path.Combine(root, "postgres.log");
            var opts = $"-p {options.TestRestorePort} -c listen_addresses=localhost -c archive_mode=off -c shared_buffers=128MB " +
                       "-c timescaledb.max_background_workers=0 -c summarize_wal=off";
            var start = await _pg.RunAsync("pg_ctl", ["start", "-D", dataDir, "-w", "-t", "3600", "-l", log, "-o", opts], TimeSpan.FromHours(2), ct);
            started = true;
            if (!start.Ok) return new BackupOutcome(false, "The restored database did not start: " + start.Output + Tail(log));
            var cs = new NpgsqlConnectionStringBuilder
            {
                Host = "localhost", Port = options.TestRestorePort, Username = options.ReplicationUser,
                Password = options.ReplicationPassword, Database = database, Timeout = 30, CommandTimeout = 600,
                ApplicationName = "Ostrich test restore",
            };
            await using var conn = new NpgsqlConnection(cs.ConnectionString);
            // Wait for recovery to finish (it promotes at the end of the archive).
            for (var i = 0; ; i++)
            {
                try
                {
                    await conn.OpenAsync(ct);
                    break;
                }
                catch (NpgsqlException) when (i < 120)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
            for (var i = 0; i < 720; i++)
            {
                await using var rec = new NpgsqlCommand("SELECT pg_is_in_recovery()", conn);
                if (!(bool)(await rec.ExecuteScalarAsync(ct))!) break;
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            await using var cmd = new NpgsqlCommand(@"
                SELECT (SELECT count(*) FROM ostrich.tag), (SELECT max(ts) FROM ostrich.tag_value),
                       (SELECT count(*) FROM ostrich.schema_version)", conn);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            await rd.ReadAsync(ct);
            var tags = rd.GetInt64(0);
            var latest = rd.IsDBNull(1) ? (DateTime?)null : rd.GetDateTime(1);
            var migrations = rd.GetInt64(2);
            return new BackupOutcome(true,
                $"Test restore of {last.Label} OK in {sw.Elapsed:hh\\:mm\\:ss}: {tags:N0} tags, {migrations} migrations, newest value {(latest is { } l ? l.ToString("u") : "none")}.", last);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BackupOutcome(false, "Test restore failed: " + ex.Message);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            if (started) await _pg.RunAsync("pg_ctl", ["stop", "-D", dataDir, "-m", "immediate", "-w", "-t", "120"], TimeSpan.FromMinutes(5), CancellationToken.None);
            BackupStore.TryDelete(root);
        }
    }

    private static string Tail(string path)
    {
        try
        {
            var lines = File.ReadAllLines(path);
            return Environment.NewLine + string.Join(Environment.NewLine, lines.TakeLast(15));
        }
        catch (IOException) { return ""; }
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(to, Path.GetRelativePath(from, f));
            File.Copy(f, dest, true);
            File.SetAttributes(dest, FileAttributes.Normal);
        }
    }

    public static string Format(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):N2} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):N2} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):N1} MB",
        _ => $"{bytes / 1024.0:N0} KB",
    };
}
