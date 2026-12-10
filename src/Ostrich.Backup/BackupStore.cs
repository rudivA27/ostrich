using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ostrich.Backup;

/// <summary>Metadata written next to each base backup (ostrich-backup.json).</summary>
public sealed class BackupInfo
{
    public string Label { get; set; } = "";
    public string Kind { get; set; } = "full";      // full | incremental
    public string? Parent { get; set; }               // incremental: label of the backup it builds on
    public DateTime StartedAt { get; set; }
    public DateTime FinishedAt { get; set; }
    public string? StartWal { get; set; }
    public string? StopWal { get; set; }
    public long Bytes { get; set; }
    public bool Verified { get; set; }
    public string? PgVersion { get; set; }
    public string? Host { get; set; }

    public string Path { get; set; } = "";
}

/// <summary>
/// Layout of the backup folder:
///   base\20261210-010000-F\   full base backup (plain format, with backup_manifest)
///   base\20261211-010000-I\   incremental, builds on the previous backup
///   wal\000000010000000A0000002F.gz   archived write-ahead log
///   config\ostrich-config-20261210.json
/// </summary>
public sealed partial class BackupStore(string target)
{
    public const string InfoFile = "ostrich-backup.json";
    public string Target => target;
    public string BaseDir => Path.Combine(target, "base");
    public string ConfigDir => Path.Combine(target, "config");

    public static string NewLabel(string kind, DateTime utc) => $"{utc:yyyyMMdd-HHmmss}-{(kind == "full" ? "F" : "I")}";

    public List<BackupInfo> List()
    {
        if (!Directory.Exists(BaseDir)) return [];
        var list = new List<BackupInfo>();
        foreach (var d in Directory.EnumerateDirectories(BaseDir))
        {
            var info = Path.Combine(d, InfoFile);
            if (!File.Exists(info)) continue; // unfinished or not ours
            try
            {
                var b = JsonSerializer.Deserialize<BackupInfo>(File.ReadAllText(info), BackupOptions.Json);
                if (b is null) continue;
                b.Path = d;
                list.Add(b);
            }
            catch (JsonException) { /* damaged: ignore */ }
        }
        return list.OrderBy(b => b.StartedAt).ToList();
    }

    public void Save(BackupInfo b) =>
        File.WriteAllText(Path.Combine(b.Path, InfoFile), JsonSerializer.Serialize(b, BackupOptions.Json));

    /// <summary>The backups needed to restore <paramref name="last"/>: its full backup, then each incremental in order.</summary>
    public List<BackupInfo> Chain(BackupInfo last)
    {
        var all = List().ToDictionary(b => b.Label);
        var chain = new List<BackupInfo> { last };
        var cur = last;
        while (cur.Kind == "incremental")
        {
            if (cur.Parent is null || !all.TryGetValue(cur.Parent, out var parent))
                throw new InvalidOperationException($"Backup {cur.Label} builds on {cur.Parent}, which is missing.");
            chain.Insert(0, parent);
            cur = parent;
        }
        return chain;
    }

    /// <summary>
    /// Deletes backup chains whose full backup is older than <paramref name="keep"/>, always
    /// keeping the newest chain. Returns the start WAL segment of the oldest backup kept.
    /// </summary>
    public (int Deleted, string? OldestWal) Prune(TimeSpan keep, DateTime nowUtc)
    {
        var all = List();
        var fulls = all.Where(b => b.Kind == "full").OrderBy(b => b.StartedAt).ToList();
        var deleted = 0;
        if (fulls.Count > 1)
        {
            var newest = fulls[^1];
            foreach (var full in fulls.Where(f => f != newest && nowUtc - f.StartedAt > keep))
            {
                // Its chain lasts until the next full backup.
                var nextFull = fulls.FirstOrDefault(f => f.StartedAt > full.StartedAt);
                foreach (var b in all.Where(b => b.StartedAt >= full.StartedAt && (nextFull is null || b.StartedAt < nextFull.StartedAt)))
                {
                    TryDelete(b.Path);
                    deleted++;
                }
            }
        }
        // Remove leftovers of interrupted backups.
        if (Directory.Exists(BaseDir))
            foreach (var d in Directory.EnumerateDirectories(BaseDir, "*.partial")) TryDelete(d);
        var oldest = List().OrderBy(b => b.StartedAt).FirstOrDefault(b => b.StartWal is not null)?.StartWal;
        return (deleted, oldest);
    }

    public int PruneConfig(TimeSpan keep, DateTime nowUtc)
    {
        if (!Directory.Exists(ConfigDir)) return 0;
        var n = 0;
        foreach (var f in new DirectoryInfo(ConfigDir).EnumerateFiles("ostrich-config-*.json"))
            if (nowUtc - f.LastWriteTimeUtc > keep) { f.Delete(); n++; }
        return n;
    }

    public static long DirectorySize(string path) =>
        new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    public static void TryDelete(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            // Clear read-only flags (pg_basebackup copies them) before deleting.
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(path, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"START WAL LOCATION: [0-9A-F/]+ \(file ([0-9A-F]{24})\)")]
    private static partial Regex StartWalLine();

    /// <summary>First WAL segment a base backup needs, from its backup_label.</summary>
    public static string? ReadStartWal(string backupDir)
    {
        var label = Path.Combine(backupDir, "backup_label");
        if (!File.Exists(label)) return null;
        var m = StartWalLine().Match(File.ReadAllText(label));
        return m.Success ? m.Groups[1].Value : null;
    }
}
