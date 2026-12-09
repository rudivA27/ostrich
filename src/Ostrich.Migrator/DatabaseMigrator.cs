using DbUp;
using DbUp.Engine;
using DbUp.Engine.Output;
using Npgsql;

namespace Ostrich.Migrator;

/// <summary>
/// Applies the numbered SQL migrations in db/migrations, which are embedded in
/// this assembly. Each script runs once, in name order, inside a transaction,
/// and is recorded in ostrich.schema_version.
/// </summary>
public static class DatabaseMigrator
{
    public static DatabaseUpgradeResult Upgrade(string connectionString, bool createDatabase, IUpgradeLog? log = null)
    {
        if (createDatabase)
        {
            EnsureDatabase.For.PostgresqlDatabase(connectionString, log ?? new NoOpUpgradeLog());
        }

        EnsureJournalSchema(connectionString);

        var builder = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(typeof(DatabaseMigrator).Assembly, name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .JournalToPostgresqlTable("ostrich", "schema_version")
            .WithTransactionPerScript();

        builder = log is null ? builder.LogToNowhere() : builder.LogTo(log);
        return builder.Build().PerformUpgrade();
    }

    public static IReadOnlyList<string> PendingScripts(string connectionString)
    {
        EnsureJournalSchema(connectionString);
        return DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(typeof(DatabaseMigrator).Assembly, name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .JournalToPostgresqlTable("ostrich", "schema_version")
            .LogToNowhere()
            .Build()
            .GetScriptsToExecute()
            .Select(s => s.Name)
            .ToList();
    }

    // The journal lives in the ostrich schema, which must exist before DbUp reads it.
    private static void EnsureJournalSchema(string connectionString)
    {
        using var conn = new NpgsqlConnection(connectionString);
        conn.Open();
        using var cmd = new NpgsqlCommand("CREATE SCHEMA IF NOT EXISTS ostrich", conn);
        cmd.ExecuteNonQuery();
    }
}
