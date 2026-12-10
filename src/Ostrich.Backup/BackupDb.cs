using System.Text.Json;
using Dapper;
using Npgsql;

namespace Ostrich.Backup;

/// <summary>Site backup settings (from ostrich.instance_setting).</summary>
public sealed class SiteBackupSettings
{
    public bool Enabled { get; set; }
    public string Target { get; set; } = "";
    public DayOfWeek FullDay { get; set; } = DayOfWeek.Sunday;
    public TimeOnly Time { get; set; } = new(1, 0);
    public int KeepWeeks { get; set; } = 4;
    public bool TestRestore { get; set; } = true;
    public string ShareUser { get; set; } = "";
    public byte[]? SharePasswordProtected { get; set; }
    public int SpoolLimitGb { get; set; } = 20;
}

/// <summary>The backup service's view of the Ostrich database: settings in, status out.</summary>
public sealed class BackupDb(string connectionString)
{
    private NpgsqlConnection Open()
    {
        var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = "Ostrich Backup" }.ConnectionString);
        c.Open();
        return c;
    }

    public SiteBackupSettings GetSettings()
    {
        using var c = Open();
        var rows = c.Query<(string Key, string Value)>("SELECT key, value #>> '{}' FROM ostrich.instance_setting WHERE key LIKE 'backup.%'")
            .ToDictionary(r => r.Key, r => r.Value);
        string Get(string k, string d) => rows.TryGetValue(k, out var v) && v is not null ? v : d;
        var s = new SiteBackupSettings
        {
            Enabled = bool.TryParse(Get("backup.enabled", "false"), out var e) && e,
            Target = Get("backup.target", "").Trim(),
            FullDay = Enum.TryParse<DayOfWeek>(Get("backup.full_day", "Sunday"), true, out var d) ? d : DayOfWeek.Sunday,
            Time = TimeOnly.TryParse(Get("backup.time", "01:00"), out var t) ? t : new TimeOnly(1, 0),
            KeepWeeks = int.TryParse(Get("backup.keep_weeks", "4"), out var k) ? Math.Clamp(k, 1, 520) : 4,
            TestRestore = !bool.TryParse(Get("backup.test_restore", "true"), out var tr) || tr,
            ShareUser = Get("backup.share_user", ""),
            SpoolLimitGb = int.TryParse(Get("backup.spool_limit_gb", "20"), out var g) ? Math.Clamp(g, 1, 10_000) : 20,
        };
        s.SharePasswordProtected = c.ExecuteScalar<byte[]?>("SELECT value FROM ostrich.backup_secret WHERE key = 'share_password'");
        return s;
    }

    public long StartRun(string kind, string? label, string? parent, string? requestedBy)
    {
        using var c = Open();
        return c.ExecuteScalar<long>(
            "INSERT INTO ostrich.backup_run (kind, label, parent, requested_by) VALUES (@kind, @label, @parent, @requestedBy) RETURNING run_id",
            new { kind, label, parent, requestedBy });
    }

    public void FinishRun(long runId, bool ok, string? message, long? bytes = null, string? startWal = null, bool? verified = null, string? label = null)
    {
        using var c = Open();
        c.Execute(@"UPDATE ostrich.backup_run SET status = @status, finished_at = now(), message = @message, bytes = @bytes,
                    start_wal = @startWal, verified = @verified, label = COALESCE(@label, label) WHERE run_id = @runId",
            new { runId, status = ok ? "ok" : "failed", message = message?.Length > 4000 ? message[..4000] : message, bytes, startWal, verified, label });
    }

    /// <summary>Runs left "running" by a crash or restart are marked failed.</summary>
    public void FailStaleRuns()
    {
        using var c = Open();
        c.Execute("UPDATE ostrich.backup_run SET status = 'failed', finished_at = now(), message = 'Interrupted (service stopped or restarted)' WHERE status = 'running'");
    }

    public sealed record Request(long RequestId, string Kind, string RequestedBy);

    public Request? TakeRequest()
    {
        using var c = Open();
        return c.QueryFirstOrDefault<Request>(@"
            UPDATE ostrich.backup_request SET taken_at = now()
            WHERE request_id = (SELECT request_id FROM ostrich.backup_request WHERE taken_at IS NULL ORDER BY request_id LIMIT 1)
            RETURNING request_id, kind, requested_by");
    }

    public DateTime? LastOk(string kind)
    {
        using var c = Open();
        return c.ExecuteScalar<DateTime?>("SELECT max(started_at) FROM ostrich.backup_run WHERE kind = @kind AND status = 'ok'", new { kind });
    }

    public void SaveState(object state)
    {
        using var c = Open();
        c.Execute(@"UPDATE ostrich.backup_state SET heartbeat_at = now(), service_version = @Version, host = @Host,
                      target_ok = @TargetOk, target_message = @TargetMessage, target_free_bytes = @FreeBytes, target_total_bytes = @TotalBytes,
                      wal_last_shipped = COALESCE(@LastShipped, wal_last_shipped),
                      wal_shipped_at = CASE WHEN @LastShipped IS NULL THEN wal_shipped_at ELSE now() END,
                      wal_spool_files = @SpoolFiles, wal_spool_bytes = @SpoolBytes,
                      wal_chain_broken_at = CASE WHEN @ChainBroken THEN COALESCE(wal_chain_broken_at, now()) END,
                      archiver_failed = (SELECT failed_count FROM pg_stat_archiver),
                      archiver_last_failed_wal = (SELECT last_failed_wal FROM pg_stat_archiver)", state);
    }

    /// <summary>Configuration export: everything needed to rebuild the site's setup (no password hashes or keys).</summary>
    public string ExportConfiguration()
    {
        using var c = Open();
        var export = new Dictionary<string, object?>
        {
            ["exported_at"] = DateTime.UtcNow,
            ["schema_version"] = c.Query<string>("SELECT scriptname FROM ostrich.schema_version ORDER BY schemaversionsid").ToList(),
        };
        foreach (var (name, sql) in new[]
        {
            ("settings", "SELECT key, value, description FROM ostrich.instance_setting ORDER BY key"),
            ("signal_types", "SELECT * FROM ostrich.signal_type ORDER BY name"),
            ("collectors", "SELECT collector_id, name, host, enabled, state FROM ostrich.collector ORDER BY collector_id"),
            ("sources", "SELECT * FROM ostrich.source ORDER BY source_id"),
            ("tags", "SELECT * FROM ostrich.tag ORDER BY tag_id"),
            ("tag_aliases", "SELECT * FROM ostrich.tag_alias ORDER BY alias"),
            ("users", "SELECT user_id, username, display_name, email, roles, enabled FROM ostrich.app_user ORDER BY user_id"),
        })
        {
            export[name] = JsonSerializer.Deserialize<JsonElement>(
                c.ExecuteScalar<string>($"SELECT COALESCE(json_agg(x), '[]')::text FROM ({sql}) x") ?? "[]");
        }
        return JsonSerializer.Serialize(export, BackupOptions.Json);
    }
}
