using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Ostrich.Backup;

/// <summary>
/// Write-ahead log archiving in two steps, so PostgreSQL never waits on a slow or missing backup
/// drive: archive_command copies each finished WAL file into a local spool folder (fast, same
/// disk), and the backup service ships the spool to the backup folder, compressed.
/// </summary>
public static partial class WalArchive
{
    public const string ChainBrokenFile = "CHAIN-BROKEN";

    [GeneratedRegex("^[0-9A-F]{24}$")]
    public static partial Regex SegmentName();

    /// <summary>
    /// archive_command: ostrich-backup archive-wal "%p" "%f". Exit 0 tells PostgreSQL the file is
    /// safe and may be recycled. When backups are off, or the spool is full, the file is not
    /// kept (exit 0 all the same, so pg_wal never fills the server's disk) and the chain is
    /// marked broken so the next backup is a full one.
    /// </summary>
    public static int Archive(string path, string name, string spool)
    {
        var cfg = ArchiveConfig.Read(spool);
        if (cfg is not { Enabled: true }) return 0;
        var dest = Path.Combine(spool, name);
        var src = new FileInfo(path);
        if (!src.Exists)
        {
            Console.Error.WriteLine($"archive-wal: {path} does not exist");
            return 1;
        }
        if (File.Exists(dest))
        {
            // Already archived (PostgreSQL retries after a crash): fine only if identical.
            if (SameContent(src.FullName, dest)) return 0;
            Console.Error.WriteLine($"archive-wal: {dest} exists with different content");
            return 1;
        }
        long used = 0;
        foreach (var f in new DirectoryInfo(spool).EnumerateFiles()) used += f.Length;
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(spool))!).AvailableFreeSpace;
        if (used + src.Length > cfg.SpoolLimitBytes || free - src.Length < cfg.MinFreeBytes)
        {
            File.AppendAllText(Path.Combine(spool, ChainBrokenFile), $"{DateTime.UtcNow:O} dropped {name}{Environment.NewLine}");
            return 0;
        }
        var tmp = dest + ".tmp";
        using (var input = new FileStream(src.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
        {
            input.CopyTo(output);
            output.Flush(true);
        }
        File.Move(tmp, dest);
        return 0;
    }

    /// <summary>restore_command: ostrich-backup restore-wal "%f" "%p" [backup folder].</summary>
    public static int Restore(string name, string destPath, string target, string spool)
    {
        var walDir = Path.Combine(target, "wal");
        try
        {
            var gz = Path.Combine(walDir, name + ".gz");
            var plain = Path.Combine(walDir, name);
            var spooled = Path.Combine(spool, name);
            var tmp = destPath + ".ostrich-tmp";
            if (File.Exists(gz))
            {
                using var input = new GZipStream(File.OpenRead(gz), CompressionMode.Decompress);
                using var output = File.Create(tmp);
                input.CopyTo(output);
            }
            else if (File.Exists(plain)) File.Copy(plain, tmp, true);
            else if (File.Exists(spooled)) File.Copy(spooled, tmp, true);
            else return 1; // not archived (normal at the end of recovery)
            File.Move(tmp, destPath, overwrite: true);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"restore-wal {name}: {ex.Message}");
            return 1;
        }
    }

    private static bool SameContent(string a, string b)
    {
        var fa = new FileInfo(a);
        var fb = new FileInfo(b);
        if (fa.Length != fb.Length) return false;
        using var sa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sb = File.OpenRead(b);
        var ba = new byte[1 << 16];
        var bb = new byte[1 << 16];
        int n;
        while ((n = sa.Read(ba, 0, ba.Length)) > 0)
        {
            sb.ReadExactly(bb, 0, n);
            if (!ba.AsSpan(0, n).SequenceEqual(bb.AsSpan(0, n))) return false;
        }
        return true;
    }

    public sealed record ShipResult(int Files, string? LastShipped, int SpoolFiles, long SpoolBytes, bool ChainBroken, string? Error);

    /// <summary>Moves spooled WAL files to the backup folder (segments gzip-compressed), oldest first.</summary>
    public static ShipResult Ship(string spool, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(spool);
        var walDir = Path.Combine(target, "wal");
        string? last = null;
        var n = 0;
        string? error = null;
        try
        {
            Directory.CreateDirectory(walDir);
            foreach (var f in new DirectoryInfo(spool).EnumerateFiles().Where(IsWal).OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var compress = SegmentName().IsMatch(f.Name);
                var dest = Path.Combine(walDir, compress ? f.Name + ".gz" : f.Name);
                var tmp = dest + ".tmp";
                using (var input = f.OpenRead())
                using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    if (compress)
                    {
                        using var gz = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
                        input.CopyTo(gz);
                    }
                    else input.CopyTo(output);
                    output.Flush(true);
                }
                if (compress) CheckGzip(tmp, f.Length);
                File.Move(tmp, dest, overwrite: true);
                f.Delete();
                last = f.Name;
                n++;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        var left = new DirectoryInfo(spool).EnumerateFiles().Where(IsWal).ToList();
        return new ShipResult(n, last, left.Count, left.Sum(f => f.Length), File.Exists(Path.Combine(spool, ChainBrokenFile)), error);
    }

    private static bool IsWal(FileInfo f) =>
        !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && f.Name != ChainBrokenFile && f.Name != "archive.json";

    private static void CheckGzip(string path, long expected)
    {
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        var buf = new byte[1 << 16];
        long total = 0;
        int n;
        while ((n = gz.Read(buf, 0, buf.Length)) > 0) total += n;
        if (total != expected) throw new IOException($"Compressed WAL copy {path} is damaged ({total} of {expected} bytes).");
    }

    /// <summary>Deletes archived WAL older than <paramref name="oldestNeeded"/> (a segment name). History files stay.</summary>
    public static int Prune(string target, string oldestNeeded)
    {
        var walDir = Path.Combine(target, "wal");
        if (!Directory.Exists(walDir)) return 0;
        var n = 0;
        foreach (var f in new DirectoryInfo(walDir).EnumerateFiles())
        {
            var seg = f.Name.Length >= 24 ? f.Name[..24] : "";
            if (!SegmentName().IsMatch(seg) || f.Name.EndsWith(".history", StringComparison.Ordinal)) continue;
            if (string.CompareOrdinal(seg, oldestNeeded) < 0)
            {
                f.Delete();
                n++;
            }
        }
        return n;
    }
}
