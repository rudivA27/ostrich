using System.Text.Json;
using Dapper;
using Ostrich.Server.Data;

namespace Ostrich.Server.Reporting;

public sealed class BackupSettingsModel
{
    public bool Enabled { get; set; }
    public string Target { get; set; } = "";
    public string FullDay { get; set; } = "Sunday";
    public TimeOnly Time { get; set; } = new(1, 0);
    public int KeepWeeks { get; set; } = 4;
    public bool TestRestore { get; set; } = true;
    public string ShareUser { get; set; } = "";
    public int SpoolLimitGb { get; set; } = 20;
    public bool HasSharePassword { get; set; }
}

public sealed record BackupRunRow(long RunId, string Kind, string Status, string? Label, DateTime StartedAt, DateTime? FinishedAt,
    long? Bytes, bool? Verified, string? RequestedBy, string? Message);

public sealed record BackupStateRow(DateTime? HeartbeatAt, string? ServiceVersion, string? Host, bool? TargetOk, string? TargetMessage,
    long? TargetFreeBytes, long? TargetTotalBytes, string? WalLastShipped, DateTime? WalShippedAt, int? WalSpoolFiles, long? WalSpoolBytes,
    DateTime? WalChainBrokenAt, long? ArchiverFailed, string? ArchiverLastFailedWal);

/// <summary>Problems an administrator should see on the overview page.</summary>
public sealed record HealthIssue(string Severity, string Text, string Link);

/// <summary>Backup settings and status for the web interface. The Ostrich Backup service does the work.</summary>
public sealed class BackupRepository(Db db)
{
    public async Task<BackupSettingsModel> GetSettingsAsync()
    {
        await using var c = await db.OpenAsync();
        var rows = (await c.QueryAsync<(string Key, string Value)>(
            "SELECT key, value #>> '{}' FROM ostrich.instance_setting WHERE key LIKE 'backup.%'")).ToDictionary(r => r.Key, r => r.Value);
        string Get(string k, string d) => rows.TryGetValue(k, out var v) ? v : d;
        return new BackupSettingsModel
        {
            Enabled = Get("backup.enabled", "false") == "true",
            Target = Get("backup.target", ""),
            FullDay = Get("backup.full_day", "Sunday"),
            Time = TimeOnly.TryParse(Get("backup.time", "01:00"), out var t) ? t : new TimeOnly(1, 0),
            KeepWeeks = int.TryParse(Get("backup.keep_weeks", "4"), out var k) ? k : 4,
            TestRestore = Get("backup.test_restore", "true") == "true",
            ShareUser = Get("backup.share_user", ""),
            SpoolLimitGb = int.TryParse(Get("backup.spool_limit_gb", "20"), out var g) ? g : 20,
            HasSharePassword = await c.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM ostrich.backup_secret WHERE key = 'share_password')"),
        };
    }

    public Task SaveSettingsAsync(string actor, BackupSettingsModel s, string? newSharePassword)
    {
        s.Target = s.Target.Trim();
        if (s.Enabled && s.Target.Length == 0) throw new ValidationException("Choose a backup folder: a drive such as E:\\OstrichBackup or a share such as \\\\nas\\backup\\ostrich.");
        if (s.Target.Length > 0 && !(s.Target.StartsWith(@"\\") || (s.Target.Length >= 3 && char.IsLetter(s.Target[0]) && s.Target[1] == ':' && s.Target[2] == '\\') || s.Target.StartsWith('/')))
            throw new ValidationException("The backup folder must be a full path: E:\\OstrichBackup or \\\\server\\share\\folder.");
        if (s.Target.Length >= 2 && char.ToUpperInvariant(s.Target[0]) == 'C' && s.Target[1] == ':')
            throw new ValidationException("Backups on drive C: (the server's own disk) do not survive a disk failure. Use an external drive or a network share.");
        if (s.KeepWeeks is < 1 or > 520) throw new ValidationException("Keep between 1 and 520 weeks of backups.");
        if (s.SpoolLimitGb is < 1 or > 10_000) throw new ValidationException("The WAL spool limit must be between 1 and 10,000 GB.");
        if (!Enum.TryParse<DayOfWeek>(s.FullDay, out _)) throw new ValidationException("Choose the day for full backups.");
        return db.ChangeAsync(actor, async (c, t) =>
        {
            foreach (var (k, v) in new (string, object)[]
            {
                ("backup.enabled", s.Enabled), ("backup.target", s.Target), ("backup.full_day", s.FullDay),
                ("backup.time", s.Time.ToString("HH:mm")), ("backup.keep_weeks", s.KeepWeeks), ("backup.test_restore", s.TestRestore),
                ("backup.share_user", s.ShareUser.Trim()), ("backup.spool_limit_gb", s.SpoolLimitGb),
            })
            {
                await c.ExecuteAsync("UPDATE ostrich.instance_setting SET value = @v::jsonb WHERE key = @k AND value <> @v::jsonb",
                    new { k, v = JsonSerializer.Serialize(v) }, t);
            }
            if (newSharePassword is not null)
            {
                if (newSharePassword.Length == 0)
                    await c.ExecuteAsync("DELETE FROM ostrich.backup_secret WHERE key = 'share_password'", transaction: t);
                else if (OperatingSystem.IsWindows())
                {
                    var blob = System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(newSharePassword), null,
                        System.Security.Cryptography.DataProtectionScope.LocalMachine);
                    await c.ExecuteAsync(@"INSERT INTO ostrich.backup_secret (key, value) VALUES ('share_password', @blob)
                        ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, updated_at = now()", new { blob }, t);
                }
                else throw new ValidationException("Share passwords can only be stored on Windows.");
            }
        });
    }

    public async Task<BackupStateRow?> GetStateAsync()
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<BackupStateRow>(@"
            SELECT heartbeat_at, service_version, host, target_ok, target_message, target_free_bytes, target_total_bytes,
                   wal_last_shipped, wal_shipped_at, wal_spool_files, wal_spool_bytes, wal_chain_broken_at, archiver_failed, archiver_last_failed_wal
            FROM ostrich.backup_state");
    }

    public async Task<List<BackupRunRow>> GetRunsAsync(int limit = 100)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<BackupRunRow>(@"
            SELECT run_id, kind, status, label, started_at, finished_at, bytes, verified, requested_by, message
            FROM ostrich.backup_run ORDER BY run_id DESC LIMIT @limit", new { limit })).ToList();
    }

    public async Task<int> PendingRequestsAsync()
    {
        await using var c = await db.OpenAsync();
        return await c.ExecuteScalarAsync<int>("SELECT count(*)::int FROM ostrich.backup_request WHERE taken_at IS NULL");
    }

    public Task RequestAsync(string actor, string kind) => db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
        "INSERT INTO ostrich.backup_request (kind, requested_by) VALUES (@kind, @actor)", new { kind, actor }, t));

    /// <summary>Backup and rollup problems for the overview page.</summary>
    public async Task<List<HealthIssue>> GetIssuesAsync()
    {
        var issues = new List<HealthIssue>();
        await using var c = await db.OpenAsync();
        var s = await GetSettingsAsync();
        var st = await GetStateAsync();
        if (!s.Enabled)
            issues.Add(new("warn", "Backups are turned off. Set a backup drive or network share.", "backups"));
        else
        {
            if (st?.HeartbeatAt is not { } hb || DateTime.UtcNow - hb > TimeSpan.FromMinutes(5))
                issues.Add(new("bad", "The Ostrich Backup service is not running.", "backups"));
            else if (st.TargetOk == false)
                issues.Add(new("bad", $"Backup folder problem: {st.TargetMessage}", "backups"));
            var lastOk = await c.ExecuteScalarAsync<DateTime?>(
                "SELECT max(started_at) FROM ostrich.backup_run WHERE kind IN ('full','incremental') AND status = 'ok'");
            if (lastOk is null) issues.Add(new("warn", "No backup has been taken yet.", "backups"));
            else if (DateTime.UtcNow - lastOk > TimeSpan.FromHours(26))
                issues.Add(new("bad", $"The last good backup is from {lastOk.Value.ToLocalTime():ddd d MMM HH:mm}.", "backups"));
            var lastFailed = await c.QueryFirstOrDefaultAsync<BackupRunRow>(@"
                SELECT run_id, kind, status, label, started_at, finished_at, bytes, verified, requested_by, message
                FROM ostrich.backup_run WHERE kind <> 'prune' ORDER BY run_id DESC LIMIT 1");
            if (lastFailed is { Status: "failed" })
                issues.Add(new("bad", $"The last {lastFailed.Kind.Replace('_', ' ')} failed: {lastFailed.Message}", "backups"));
            if (st?.WalSpoolBytes > 1L << 30)
                issues.Add(new("warn", $"{st.WalSpoolFiles} WAL files are waiting to be copied to the backup folder.", "backups"));
            if (st?.WalChainBrokenAt is { } broken)
                issues.Add(new("warn", $"WAL was dropped on {broken.ToLocalTime():d MMM HH:mm} because the backup folder was unreachable too long; the next backup is a full one.", "backups"));
        }
        var rollErr = await c.ExecuteScalarAsync<string?>("SELECT string_agg(level || ': ' || last_error, '; ') FROM ostrich.rollup_state WHERE last_error IS NOT NULL");
        if (rollErr is not null) issues.Add(new("bad", "Rollup calculation error: " + rollErr, "corrections"));
        var behind = await c.ExecuteScalarAsync<DateTime?>("SELECT done_until FROM ostrich.rollup_state WHERE level = '1h'");
        if (behind is { } b && DateTime.UtcNow - b > TimeSpan.FromHours(3))
            issues.Add(new("warn", $"Hourly rollups are catching up (done until {b.ToLocalTime():d MMM HH:mm}).", "corrections"));
        var review = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM ostrich.rollup_edit_review");
        if (review > 0) issues.Add(new("warn", $"{review} rollup correction(s) need review: the calculated value changed after they were made.", "corrections"));
        return issues;
    }
}
