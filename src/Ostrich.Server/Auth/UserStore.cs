using Dapper;
using Microsoft.AspNetCore.Identity;
using Ostrich.Server.Data;

namespace Ostrich.Server.Auth;

public sealed class AppUser
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string PasswordHash { get; set; } = "";
    public string[] Roles { get; set; } = [Auth.Roles.Viewer];
    public bool Enabled { get; set; } = true;
    public bool MustChangePassword { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Local Ostrich accounts (ostrich.app_user). Passwords are PBKDF2-hashed by ASP.NET Core Identity.</summary>
public sealed class UserStore(Db db)
{
    public const int MinPasswordLength = 10;
    private readonly PasswordHasher<AppUser> _hasher = new();

    public async Task<bool> AnyUsersAsync()
    {
        await using var c = await db.OpenAsync();
        return await c.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM ostrich.app_user)");
    }

    public async Task<List<AppUser>> GetAllAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<AppUser>("SELECT * FROM ostrich.app_user ORDER BY lower(username)")).ToList();
    }

    public async Task<AppUser?> GetAsync(int id)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<AppUser>("SELECT * FROM ostrich.app_user WHERE user_id=@id", new { id });
    }

    /// <summary>Checks a sign-in. Returns the user, or null for a wrong name, wrong password or disabled account.</summary>
    public async Task<AppUser?> VerifyAsync(string username, string password)
    {
        await using var c = await db.OpenAsync();
        var u = await c.QuerySingleOrDefaultAsync<AppUser>("SELECT * FROM ostrich.app_user WHERE lower(username)=lower(@username)", new { username });
        if (u is null || !u.Enabled)
        {
            _hasher.HashPassword(new AppUser(), password); // same work either way
            return null;
        }
        var result = _hasher.VerifyHashedPassword(u, u.PasswordHash, password);
        if (result == PasswordVerificationResult.Failed) return null;
        if (result == PasswordVerificationResult.SuccessRehashNeeded) u.PasswordHash = _hasher.HashPassword(u, password);
        await c.ExecuteAsync("UPDATE ostrich.app_user SET last_login_at=now(), password_hash=@PasswordHash WHERE user_id=@UserId", u);
        return u;
    }

    /// <summary>Creates the first administrator. Fails if any account already exists.</summary>
    public Task CreateFirstAdminAsync(string username, string? displayName, string password)
    {
        CheckPassword(password);
        var u = new AppUser { Username = username.Trim(), DisplayName = displayName, Roles = [Auth.Roles.Administrator] };
        u.PasswordHash = _hasher.HashPassword(u, password);
        return db.ChangeAsync(u.Username, async (c, t) =>
        {
            await c.ExecuteAsync("LOCK TABLE ostrich.app_user IN EXCLUSIVE MODE", transaction: t);
            if (await c.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM ostrich.app_user)", transaction: t))
                throw new ValidationException("An administrator already exists. Sign in instead.");
            await Insert(c, t, u);
        });
    }

    public Task CreateAsync(string actor, AppUser u, string password)
    {
        Validate(u);
        CheckPassword(password);
        u.PasswordHash = _hasher.HashPassword(u, password);
        return db.ChangeAsync(actor, (c, t) => Insert(c, t, u));
    }

    private static Task Insert(System.Data.IDbConnection c, System.Data.IDbTransaction t, AppUser u) => c.ExecuteAsync(@"
        INSERT INTO ostrich.app_user (username, display_name, email, password_hash, roles, enabled, must_change_password)
        VALUES (@Username, @DisplayName, @Email, @PasswordHash, @Roles, @Enabled, @MustChangePassword)", u, t);

    /// <summary>Updates details and roles. Refuses to remove the last enabled administrator.</summary>
    public Task UpdateAsync(string actor, AppUser u)
    {
        Validate(u);
        return db.ChangeAsync(actor, async (c, t) =>
        {
            await c.ExecuteAsync(@"UPDATE ostrich.app_user SET username=@Username, display_name=@DisplayName, email=@Email,
                                   roles=@Roles, enabled=@Enabled, must_change_password=@MustChangePassword WHERE user_id=@UserId", u, t);
            await EnsureAnAdmin(c, t);
        });
    }

    public Task DeleteAsync(string actor, int id) => db.ChangeAsync(actor, async (c, t) =>
    {
        await c.ExecuteAsync("DELETE FROM ostrich.app_user WHERE user_id=@id", new { id }, t);
        await EnsureAnAdmin(c, t);
    });

    public Task SetPasswordAsync(string actor, int id, string password, bool mustChange)
    {
        CheckPassword(password);
        var hash = _hasher.HashPassword(new AppUser(), password);
        return db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
            "UPDATE ostrich.app_user SET password_hash=@hash, must_change_password=@mustChange WHERE user_id=@id", new { id, hash, mustChange }, t));
    }

    public async Task ChangeOwnPasswordAsync(int id, string current, string next)
    {
        var u = await GetAsync(id) ?? throw new ValidationException("Account not found.");
        if (_hasher.VerifyHashedPassword(u, u.PasswordHash, current) == PasswordVerificationResult.Failed)
            throw new ValidationException("The current password is wrong.");
        if (current == next) throw new ValidationException("Choose a password you have not used here before.");
        await SetPasswordAsync(u.Username, id, next, mustChange: false);
    }

    private static async Task EnsureAnAdmin(System.Data.IDbConnection c, System.Data.IDbTransaction t)
    {
        var admins = await c.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM ostrich.app_user WHERE enabled AND 'Administrator' = ANY(roles)", transaction: t);
        if (admins == 0) throw new ValidationException("At least one enabled administrator must remain.");
    }

    private static void Validate(AppUser u)
    {
        u.Username = u.Username.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(u.Username, "^[A-Za-z0-9._@-]{2,64}$"))
            throw new ValidationException("User name: 2 to 64 letters, digits, dots, dashes, underscores or @.");
        if (u.Roles.Length == 0) throw new ValidationException("Give the user at least one role.");
        if (u.Roles.Except(Auth.Roles.All).Any()) throw new ValidationException("Unknown role.");
    }

    public static void CheckPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            throw new ValidationException($"Passwords need at least {MinPasswordLength} characters.");
    }
}
