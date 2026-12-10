using System.Data;
using Npgsql;

namespace Ostrich.Server.Data;

/// <summary>
/// Opens connections to the Ostrich database. Changes run in a transaction that
/// sets ostrich.actor, so the audit log records the signed-in user.
/// </summary>
public sealed class Db(NpgsqlDataSource dataSource)
{
    public NpgsqlDataSource DataSource => dataSource;

    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct = default) =>
        await dataSource.OpenConnectionAsync(ct);

    public async Task<T> ChangeAsync<T>(string actor, Func<NpgsqlConnection, IDbTransaction, Task<T>> work, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand("SELECT set_config('ostrich.actor', @a, true)", conn, tx))
        {
            cmd.Parameters.AddWithValue("a", actor);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var result = await work(conn, tx);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task ChangeAsync(string actor, Func<NpgsqlConnection, IDbTransaction, Task> work, CancellationToken ct = default) =>
        ChangeAsync<bool>(actor, async (c, t) => { await work(c, t); return true; }, ct);
}

/// <summary>A change was refused for a reason the user can fix.</summary>
public sealed class ValidationException(string message) : Exception(message);

public static class DbErrors
{
    /// <summary>Turns common PostgreSQL constraint errors into plain messages.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        ValidationException v => v.Message,
        PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } p => $"That name is already in use ({p.ConstraintName}).",
        PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation } p =>
            $"It is still in use by other items ({p.TableName}). Remove or reassign those first.",
        PostgresException { SqlState: PostgresErrorCodes.CheckViolation } p => $"A value is out of range ({p.ConstraintName}).",
        PostgresException p => p.MessageText,
        _ => ex.Message,
    };
}
