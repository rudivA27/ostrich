using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ostrich.Backup;

/// <summary>
/// Machine-local settings, written by the installer to %ProgramData%\Ostrich\backup.json
/// (readable by SYSTEM and administrators only): how to reach PostgreSQL for backups.
/// Schedules and the backup folder are site settings in the database.
/// </summary>
public sealed class BackupOptions
{
    /// <summary>PostgreSQL 17 bin folder (pg_basebackup, pg_combinebackup, pg_verifybackup, pg_ctl).</summary>
    public string PgBin { get; set; } = OperatingSystem.IsWindows() ? @"C:\Program Files\PostgreSQL\17\bin" : "/usr/lib/postgresql/17/bin";
    public string PgHost { get; set; } = "localhost";
    public int PgPort { get; set; } = 5432;
    /// <summary>Login with the REPLICATION attribute, used by pg_basebackup.</summary>
    public string ReplicationUser { get; set; } = "ostrich_backup";
    public string? ReplicationPassword { get; set; }
    /// <summary>Connection string for the Ostrich database (status and settings). Default: the server's, from server.json.</summary>
    public string? ConnectionString { get; set; }
    /// <summary>Port for the temporary PostgreSQL started by a test restore.</summary>
    public int TestRestorePort { get; set; } = 55432;
    /// <summary>Folder for test restores (needs about as much free space as the database).</summary>
    public string? TestRestoreDir { get; set; }

    public static string DataDirectory =>
        Environment.GetEnvironmentVariable("OSTRICH_DATA_DIR") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ostrich");

    public static string OptionsPath => Path.Combine(DataDirectory, "backup.json");

    /// <summary>Where PostgreSQL's archive_command puts WAL files until the service ships them.</summary>
    public static string SpoolDirectory => Path.Combine(DataDirectory, "wal-spool");

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static BackupOptions Load()
    {
        var o = File.Exists(OptionsPath)
            ? JsonSerializer.Deserialize<BackupOptions>(File.ReadAllText(OptionsPath), Json) ?? new BackupOptions()
            : new BackupOptions();
        o.ConnectionString ??= ServerConnectionString();
        if (Environment.GetEnvironmentVariable("OSTRICH_BACKUP_PGBIN") is { Length: > 0 } bin) o.PgBin = bin;
        if (Environment.GetEnvironmentVariable("OSTRICH_BACKUP_PGPASSWORD") is { Length: > 0 } pw) o.ReplicationPassword = pw;
        return o;
    }

    private static string? ServerConnectionString()
    {
        if (Environment.GetEnvironmentVariable("OSTRICH_ConnectionStrings__Ostrich") is { Length: > 0 } env) return env;
        var path = Path.Combine(DataDirectory, "server.json");
        if (!File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty("ConnectionStrings", out var cs) && cs.TryGetProperty("Ostrich", out var o) ? o.GetString() : null;
    }
}

/// <summary>
/// Written by the service for the archive_command (which runs as PostgreSQL's service account):
/// whether to keep WAL, and how much may pile up locally.
/// </summary>
public sealed class ArchiveConfig
{
    public bool Enabled { get; set; }
    public long SpoolLimitBytes { get; set; } = 20L << 30;
    /// <summary>Keep this much free disk on the server: past it WAL is dropped and the next backup is a full one.</summary>
    public long MinFreeBytes { get; set; } = 5L << 30;

    public static string PathIn(string spool) => System.IO.Path.Combine(spool, "archive.json");

    public static ArchiveConfig? Read(string spool)
    {
        try
        {
            var p = PathIn(spool);
            return File.Exists(p) ? JsonSerializer.Deserialize<ArchiveConfig>(File.ReadAllText(p), BackupOptions.Json) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Write(string spool)
    {
        Directory.CreateDirectory(spool);
        var p = PathIn(spool);
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, BackupOptions.Json));
        File.Move(tmp, p, overwrite: true);
    }
}
