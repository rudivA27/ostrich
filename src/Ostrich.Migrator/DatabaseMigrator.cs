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

    /// <summary>
    /// Creates or updates the login role that the Ostrich server connects as. It is a
    /// member of ostrich_service, which carries the administrator rights the server
    /// needs to act on behalf of signed-in users.
    /// </summary>
    public static void EnsureServiceLogin(string connectionString, string login, string password)
    {
        using var conn = new NpgsqlConnection(connectionString);
        conn.Open();
        var ident = new NpgsqlCommand("SELECT quote_ident(@l), quote_literal(@p), current_database()", conn);
        ident.Parameters.AddWithValue("l", login);
        ident.Parameters.AddWithValue("p", password);
        string role, literal, database;
        using (var r = ident.ExecuteReader())
        {
            r.Read();
            (role, literal, database) = (r.GetString(0), r.GetString(1), r.GetString(2));
        }
        var exists = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @l)", conn);
        exists.Parameters.AddWithValue("l", login);
        var verb = (bool)exists.ExecuteScalar()! ? "ALTER" : "CREATE";
        foreach (var sql in new[]
        {
            $"{verb} ROLE {role} LOGIN PASSWORD {literal}",
            $"GRANT ostrich_service TO {role}",
            $"GRANT CONNECT ON DATABASE \"{database.Replace("\"", "\"\"")}\" TO {role}",
        })
        {
            using var cmd = new NpgsqlCommand(sql, conn);
            cmd.ExecuteNonQuery();
        }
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
