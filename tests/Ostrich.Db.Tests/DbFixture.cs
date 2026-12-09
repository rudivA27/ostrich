using Npgsql;
using Ostrich.Migrator;

namespace Ostrich.Db.Tests;

/// <summary>
/// Runs only when OSTRICH_TEST_SERVER is set to a connection string for a
/// PostgreSQL server with TimescaleDB (no Database= needed), for example
/// "Host=localhost;Username=postgres;Password=dev".
/// </summary>
public sealed class DbFactAttribute : FactAttribute
{
    public DbFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DbFixture.ServerVariable)))
        {
            Skip = $"Set {DbFixture.ServerVariable} to run database tests.";
        }
    }
}

/// <summary>Creates a fresh, fully migrated database for each test class and drops it afterwards.</summary>
public sealed class DbFixture : IDisposable
{
    public const string ServerVariable = "OSTRICH_TEST_SERVER";

    private readonly string? _server;
    private readonly string _database = $"ostrich_test_{Guid.NewGuid():N}"[..30];

    public string ConnectionString { get; } = "";

    public DbFixture()
    {
        _server = Environment.GetEnvironmentVariable(ServerVariable);
        if (string.IsNullOrWhiteSpace(_server)) return;

        ConnectionString = new NpgsqlConnectionStringBuilder(_server) { Database = _database }.ConnectionString;
        var result = DatabaseMigrator.Upgrade(ConnectionString, createDatabase: true);
        if (!result.Successful)
        {
            throw new InvalidOperationException($"Migration failed in {result.ErrorScript?.Name}", result.Error);
        }
    }

    public NpgsqlConnection Open()
    {
        var conn = new NpgsqlConnection(ConnectionString);
        conn.Open();
        return conn;
    }

    public void Dispose()
    {
        if (string.IsNullOrWhiteSpace(_server)) return;
        NpgsqlConnection.ClearAllPools();
        using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Database = "postgres" }.ConnectionString);
        conn.Open();
        using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", conn);
        cmd.ExecuteNonQuery();
    }
}
