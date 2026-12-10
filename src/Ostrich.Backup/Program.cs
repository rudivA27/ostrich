// ostrich-backup: the Ostrich Backup Windows service, plus the commands PostgreSQL and
// administrators run:
//   ostrich-backup                          run as the service (or in a console)
//   ostrich-backup archive-wal <%p> <%f>    PostgreSQL archive_command
//   ostrich-backup restore-wal <%f> <%p> <backup folder>   restore_command
//   ostrich-backup backup full|incremental <backup folder>
//   ostrich-backup list <backup folder>
//   ostrich-backup restore <backup folder> <new data folder> [--time "2026-12-10 08:00"] [--backup <label>]
//   ostrich-backup test-restore <backup folder> [database]
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Ostrich.Backup;

if (args.Length > 0 && args[0] is not ("service" or "--service"))
{
    return await Cli.RunAsync(args);
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "Ostrich Backup");
builder.Services.AddSingleton(BackupOptions.Load());
builder.Services.AddHostedService<BackupWorker>();
await builder.Build().RunAsync();
return 0;

internal static class Cli
{
    public static async Task<int> RunAsync(string[] args)
    {
        using var factory = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
        var logger = factory.CreateLogger("ostrich-backup");
        try
        {
            switch (args[0])
            {
                case "archive-wal" when args.Length >= 3:
                    return WalArchive.Archive(args[1], args[2], BackupOptions.SpoolDirectory);
                case "restore-wal" when args.Length >= 4:
                    return WalArchive.Restore(args[1], args[2], args[3], BackupOptions.SpoolDirectory);
                case "backup" when args.Length >= 3 && args[1] is "full" or "incremental":
                {
                    var r = await new BackupEngine(BackupOptions.Load(), logger).TakeAsync(args[2], args[1], CancellationToken.None);
                    Console.WriteLine(r.Message);
                    return r.Ok ? 0 : 1;
                }
                case "list" when args.Length >= 2:
                    foreach (var b in new BackupStore(args[1]).List())
                        Console.WriteLine($"{b.Label,-20} {b.Kind,-12} {b.StartedAt:u}  {BackupEngine.Format(b.Bytes),10}  start WAL {b.StartWal}{(b.Parent is null ? "" : "  on " + b.Parent)}");
                    return 0;
                case "restore" when args.Length >= 3:
                {
                    DateTime? time = null;
                    string? label = null;
                    for (var i = 3; i < args.Length - 1; i++)
                    {
                        if (args[i] == "--time") time = DateTime.SpecifyKind(DateTime.Parse(args[++i]), DateTimeKind.Local).ToUniversalTime();
                        else if (args[i] == "--backup") label = args[++i];
                    }
                    var r = await new BackupEngine(BackupOptions.Load(), logger).PrepareRestoreAsync(args[1], label, time, args[2], null, CancellationToken.None);
                    Console.WriteLine(r.Message);
                    if (r.Ok) Console.WriteLine("Next: stop the PostgreSQL service, point it at this folder (see docs/backup-and-restore.md), start it and wait for recovery to finish.");
                    return r.Ok ? 0 : 1;
                }
                case "test-restore" when args.Length >= 2:
                {
                    var r = await new BackupEngine(BackupOptions.Load(), logger).TestRestoreAsync(args[1], args.Length > 2 ? args[2] : "ostrich", CancellationToken.None);
                    Console.WriteLine(r.Message);
                    return r.Ok ? 0 : 1;
                }
                case "ship-wal" when args.Length >= 2:
                {
                    var r = WalArchive.Ship(BackupOptions.SpoolDirectory, args[1], CancellationToken.None);
                    Console.WriteLine($"Shipped {r.Files} file(s); {r.SpoolFiles} left in the spool{(r.Error is null ? "" : "; error: " + r.Error)}");
                    return r.Error is null ? 0 : 1;
                }
                default:
                    Console.Error.WriteLine("Usage: ostrich-backup [archive-wal|restore-wal|backup|list|restore|test-restore|ship-wal] ... (see docs/backup-and-restore.md)");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
