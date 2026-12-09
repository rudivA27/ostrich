using DbUp.Engine.Output;
using Ostrich.Migrator;

// ostrich-migrate [--connection "<npgsql connection string>"] [--create-database] [--status]
// The connection string can also come from the OSTRICH_DB environment variable.

string? connection = Environment.GetEnvironmentVariable("OSTRICH_DB");
bool createDatabase = false, statusOnly = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--connection" when i + 1 < args.Length: connection = args[++i]; break;
        case "--create-database": createDatabase = true; break;
        case "--status": statusOnly = true; break;
        case "-h" or "--help":
            Console.WriteLine("Usage: ostrich-migrate [--connection <conn>] [--create-database] [--status]");
            Console.WriteLine("Connection defaults to the OSTRICH_DB environment variable.");
            return 0;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
    }
}

if (string.IsNullOrWhiteSpace(connection))
{
    Console.Error.WriteLine("No connection string. Pass --connection or set OSTRICH_DB.");
    return 2;
}

if (statusOnly)
{
    var pending = DatabaseMigrator.PendingScripts(connection);
    Console.WriteLine(pending.Count == 0 ? "Database is up to date." : $"{pending.Count} pending: {string.Join(", ", pending)}");
    return 0;
}

var result = DatabaseMigrator.Upgrade(connection, createDatabase, new ConsoleUpgradeLog());
if (!result.Successful)
{
    Console.Error.WriteLine($"Migration failed in {result.ErrorScript?.Name}: {result.Error?.Message}");
    return 1;
}
Console.WriteLine($"Applied {result.Scripts.Count()} script(s). Database is up to date.");
return 0;
