using Dapper;
using Npgsql;
using Ostrich.Server.Data;

namespace Ostrich.Server.Auth;

/// <summary>Personal read-only database logins for SQL, Python, Excel and Power BI.</summary>
public sealed class SqlLoginStore(Db db, NpgsqlDataSource dataSource)
{
    /// <param name="RemoteClients">Addresses allowed to connect from other PCs (installer /SQLCLIENTS); empty = this machine only.</param>
    public sealed record Info(string? Login, bool CanLogin, string Host, int Port, string Database, string RemoteClients);

    public async Task<Info> GetAsync(int userId)
    {
        await using var c = await db.OpenAsync();
        var login = await c.ExecuteScalarAsync<string?>("SELECT sql_login FROM ostrich.app_user WHERE user_id = @userId", new { userId });
        var canLogin = login is not null && await c.ExecuteScalarAsync<bool>("SELECT rolcanlogin FROM pg_roles WHERE rolname = @login", new { login });
        var cs = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString);
        var host = cs.Host is null or "localhost" or "127.0.0.1" or "::1" ? Environment.MachineName : cs.Host;
        var remote = await c.ExecuteScalarAsync<string?>(
            "SELECT value #>> '{}' FROM ostrich.instance_setting WHERE key = 'sql.remote_clients'") ?? "";
        return new Info(login, canLogin, host, cs.Port, cs.Database ?? "ostrich", remote);
    }

    public Task<string> SetPasswordAsync(string actor, int userId, string password)
    {
        if (password.Length < UserStore.MinPasswordLength) throw new ValidationException($"Use at least {UserStore.MinPasswordLength} characters.");
        return db.ChangeAsync(actor, (c, t) => c.ExecuteScalarAsync<string>("SELECT ostrich.set_sql_password(@userId, @password)",
            new { userId, password }, t))!;
    }

    public Task DisableAsync(string actor, int userId) =>
        db.ChangeAsync(actor, (c, t) => c.ExecuteAsync("SELECT ostrich.disable_sql_login(@userId)", new { userId }, t));
}
