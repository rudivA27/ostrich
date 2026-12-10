using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ostrich.Backup;

/// <summary>
/// The Ostrich Backup Windows service: ships WAL every few seconds, takes the scheduled daily
/// backup (full on the full-backup day, incremental otherwise), exports the configuration,
/// prunes old backups, runs a monthly test restore, and reports to the database.
/// </summary>
public sealed class BackupWorker(BackupOptions options, ILogger<BackupWorker> logger) : BackgroundService
{
    private readonly BackupEngine _engine = new(options, logger);
    private DateTime _lastStatus;
    private DateTime _lastScheduleCheck;

    // Latest result of the WAL loop, read by the backup loop.
    private volatile bool _targetOk;
    private volatile bool _chainBroken;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (options.ConnectionString is null)
        {
            logger.LogError("No database connection: {Path} has no ConnectionString and server.json was not found", BackupOptions.OptionsPath);
            return;
        }
        var db = new BackupDb(options.ConnectionString);
        logger.LogInformation("Ostrich Backup {Version} started; WAL spool {Spool}", Version, BackupOptions.SpoolDirectory);
        try { db.FailStaleRuns(); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not tidy up interrupted backup runs"); }
        // WAL shipping and status run in their own loop so a long backup or test restore never
        // holds up the write-ahead log.
        await Task.WhenAll(
            LoopAsync("WAL shipping", () => ShipTickAsync(db, ct), ct),
            LoopAsync("Backup", () => BackupTickAsync(db, ct), ct));
    }

    private async Task LoopAsync(string name, Func<Task> tick, CancellationToken ct)
    {
        await Task.Yield();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await tick();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{Loop} cycle failed", name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    public static string Version => typeof(BackupWorker).Assembly.GetName().Version?.ToString(3) ?? "?";

    private async Task ShipTickAsync(BackupDb db, CancellationToken ct)
    {
        var s = db.GetSettings();
        var spool = BackupOptions.SpoolDirectory;
        var active = s.Enabled && s.Target.Length > 0;
        new ArchiveConfig { Enabled = active, SpoolLimitBytes = (long)s.SpoolLimitGb << 30 }.Write(spool);

        string? targetError = null;
        long? free = null, total = null;
        WalArchive.ShipResult? ship = null;
        if (active)
        {
            targetError = ShareConnection.Connect(s.Target, s.ShareUser, s.SharePasswordProtected);
            if (targetError is null)
            {
                try
                {
                    Directory.CreateDirectory(s.Target);
                    // A marker file proves we can write there.
                    var probe = Path.Combine(s.Target, ".ostrich-write-test");
                    await File.WriteAllTextAsync(probe, DateTime.UtcNow.ToString("O"), ct);
                    File.Delete(probe);
                    if (!s.Target.StartsWith(@"\\") && Path.GetPathRoot(Path.GetFullPath(s.Target)) is { } root)
                    {
                        var d = new DriveInfo(root);
                        (free, total) = (d.AvailableFreeSpace, d.TotalSize);
                    }
                    else if (OperatingSystem.IsWindows() && DiskSpace.Get(s.Target) is { } ds)
                    {
                        (free, total) = ds;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    targetError = $"Cannot write to {s.Target}: {ex.Message}";
                }
            }
            if (targetError is null)
            {
                ship = WalArchive.Ship(spool, s.Target, ct);
                if (ship.Error is not null) targetError = "Shipping WAL failed: " + ship.Error;
            }
        }
        if (ship is null)
        {
            var files = Directory.Exists(spool) ? new DirectoryInfo(spool).EnumerateFiles().Where(f => f.Name is not ("archive.json" or WalArchive.ChainBrokenFile) && !f.Name.EndsWith(".tmp")).ToList() : [];
            ship = new WalArchive.ShipResult(0, null, files.Count, files.Sum(f => f.Length), File.Exists(Path.Combine(spool, WalArchive.ChainBrokenFile)), null);
        }

        if (DateTime.UtcNow - _lastStatus > TimeSpan.FromSeconds(30) || ship.Files > 0 || targetError is not null)
        {
            db.SaveState(new
            {
                Version, Host = Environment.MachineName,
                TargetOk = active ? targetError is null : (bool?)null,
                TargetMessage = !s.Enabled ? "Backups are turned off" : s.Target.Length == 0 ? "No backup folder set" : targetError ?? "OK",
                FreeBytes = free, TotalBytes = total, ship.LastShipped, ship.SpoolFiles, ship.SpoolBytes, ship.ChainBroken,
            });
            _lastStatus = DateTime.UtcNow;
        }
        _chainBroken = ship.ChainBroken;
        _targetOk = active && targetError is null;
    }

    private async Task BackupTickAsync(BackupDb db, CancellationToken ct)
    {
        var s = db.GetSettings();
        if (!s.Enabled || s.Target.Length == 0 || !_targetOk) return;
        var chainBroken = _chainBroken;

        // Requests from the web interface come first.
        if (db.TakeRequest() is { } req)
        {
            await RunAsync(db, s, req.Kind, req.RequestedBy, chainBroken, ct);
            return;
        }
        if (DateTime.UtcNow - _lastScheduleCheck < TimeSpan.FromMinutes(1)) return;
        _lastScheduleCheck = DateTime.UtcNow;

        var now = DateTime.Now;
        var due = now.Date + s.Time.ToTimeSpan();
        if (now < due) due = due.AddDays(-1);
        var lastFull = db.LastOk("full");
        var lastAny = new[] { lastFull, db.LastOk("incremental") }.Max();
        if (lastAny is null || lastAny.Value.ToLocalTime() < due)
        {
            var store = new BackupStore(s.Target);
            var hasFull = store.List().Any(b => b.Kind == "full");
            var full = !hasFull || chainBroken || due.DayOfWeek == s.FullDay
                       || lastFull is null || DateTime.UtcNow - lastFull.Value > TimeSpan.FromDays(7.5);
            await RunAsync(db, s, full ? "full" : "incremental", null, chainBroken, ct);

            var lastConfig = db.LastOk("config");
            if (lastConfig is null || lastConfig.Value.ToLocalTime() < due) ExportConfig(db, s);
            Prune(db, s);
            var lastTest = db.LastOk("test_restore");
            if (s.TestRestore && (lastTest is null || DateTime.UtcNow - lastTest.Value > TimeSpan.FromDays(30)))
                await RunAsync(db, s, "test_restore", null, false, ct);
        }
    }

    private async Task RunAsync(BackupDb db, SiteBackupSettings s, string kind, string? requestedBy, bool chainBroken, CancellationToken ct)
    {
        if (kind == "test_restore")
        {
            var run = db.StartRun("test_restore", null, null, requestedBy);
            var t = await _engine.TestRestoreAsync(s.Target, DatabaseName(), ct);
            db.FinishRun(run, t.Ok, t.Message, label: t.Backup?.Label);
            Log(t);
            return;
        }
        if (chainBroken && kind == "incremental") kind = "full";
        var id = db.StartRun(kind, null, null, requestedBy);
        var r = await _engine.TakeAsync(s.Target, kind, ct);
        db.FinishRun(id, r.Ok, r.Message, r.Backup?.Bytes, r.Backup?.StartWal, r.Backup?.Verified, r.Backup?.Label);
        Log(r);
        if (r.Ok && r.Backup?.Kind == "full")
        {
            // A new full backup starts a new, complete WAL chain.
            var marker = Path.Combine(BackupOptions.SpoolDirectory, WalArchive.ChainBrokenFile);
            if (File.Exists(marker)) File.Delete(marker);
        }
    }

    private void ExportConfig(BackupDb db, SiteBackupSettings s)
    {
        var run = db.StartRun("config", null, null, null);
        try
        {
            var store = new BackupStore(s.Target);
            Directory.CreateDirectory(store.ConfigDir);
            var path = Path.Combine(store.ConfigDir, $"ostrich-config-{DateTime.Now:yyyyMMdd-HHmm}.json");
            var json = db.ExportConfiguration();
            File.WriteAllText(path, json);
            db.FinishRun(run, true, $"Configuration exported to {path}", json.Length, label: Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            db.FinishRun(run, false, "Configuration export failed: " + ex.Message);
        }
    }

    private void Prune(BackupDb db, SiteBackupSettings s)
    {
        try
        {
            var store = new BackupStore(s.Target);
            var (deleted, oldestWal) = store.Prune(TimeSpan.FromDays(7 * s.KeepWeeks), DateTime.UtcNow);
            var wal = oldestWal is null ? 0 : WalArchive.Prune(s.Target, oldestWal);
            var cfg = store.PruneConfig(TimeSpan.FromDays(90), DateTime.UtcNow);
            if (deleted + wal + cfg > 0)
            {
                var run = db.StartRun("prune", null, null, null);
                db.FinishRun(run, true, $"Removed {deleted} old backup(s), {wal} WAL file(s), {cfg} configuration export(s).");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pruning old backups failed");
        }
    }

    private string DatabaseName() =>
        new Npgsql.NpgsqlConnectionStringBuilder(options.ConnectionString).Database ?? "ostrich";

    private void Log(BackupOutcome r)
    {
        if (r.Ok) logger.LogInformation("{Message}", r.Message);
        else logger.LogError("{Message}", r.Message);
    }
}

/// <summary>Free space on a network share (GetDiskFreeSpaceEx works with UNC paths).</summary>
public static class DiskSpace
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForUser, out ulong total, out ulong totalFree);

    public static (long Free, long Total)? Get(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var dir = path.EndsWith('\\') ? path : path + "\\";
        return GetDiskFreeSpaceEx(dir, out var free, out var total, out _) ? ((long)free, (long)total) : null;
    }
}
