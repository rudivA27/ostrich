using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Ostrich.Server.Data;

namespace Ostrich.Server.Auth;

public sealed class ApiKey
{
    public int KeyId { get; set; }
    public string Name { get; set; } = "";
    public string Prefix { get; set; } = "";
    public string Role { get; set; } = Roles.Viewer;
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>API keys for integrations. Only a SHA-256 hash of each key is stored.</summary>
public sealed class ApiKeyStore(Db db)
{
    public static readonly string[] KeyRoles = [Roles.Viewer, Roles.Analyst, Roles.RollupEditor, Roles.Engineer];
    private readonly ConcurrentDictionary<int, DateTime> _touched = new();

    public static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    public async Task<List<ApiKey>> GetAllAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<ApiKey>(
            "SELECT key_id, name, prefix, role, created_by, created_at, last_used_at, revoked_at FROM ostrich.api_key ORDER BY revoked_at NULLS FIRST, name")).ToList();
    }

    /// <summary>Creates a key and returns it. It is shown once and cannot be recovered.</summary>
    public async Task<string> CreateAsync(string actor, string name, string role)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 2) throw new ValidationException("Give the key a name, such as the system that will use it.");
        if (!KeyRoles.Contains(role)) throw new ValidationException("Choose a role for the key.");
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var key = "ost_" + RandomNumberGenerator.GetString(alphabet, 40);
        await db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
            "INSERT INTO ostrich.api_key (name, prefix, key_hash, role, created_by) VALUES (@name, @prefix, @hash, @role, @actor)",
            new { name = name.Trim(), prefix = key[..10], hash = Hash(key), role, actor }, t));
        return key;
    }

    public Task RevokeAsync(string actor, int id) => db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
        "UPDATE ostrich.api_key SET revoked_at = now() WHERE key_id = @id AND revoked_at IS NULL", new { id }, t));

    public async Task<ApiKey?> FindAsync(string key)
    {
        await using var c = await db.OpenAsync();
        var k = await c.QuerySingleOrDefaultAsync<ApiKey>(
            "SELECT key_id, name, prefix, role, created_by, created_at, last_used_at, revoked_at FROM ostrich.api_key WHERE key_hash = @h AND revoked_at IS NULL",
            new { h = Hash(key) });
        if (k is not null && (!_touched.TryGetValue(k.KeyId, out var at) || DateTime.UtcNow - at > TimeSpan.FromMinutes(5)))
        {
            _touched[k.KeyId] = DateTime.UtcNow;
            await c.ExecuteAsync("UPDATE ostrich.api_key SET last_used_at = now() WHERE key_id = @id", new { id = k.KeyId });
        }
        return k;
    }
}

/// <summary>
/// Signs in API calls that carry "Authorization: Bearer ost_..." or "X-Api-Key: ost_...".
/// </summary>
public sealed class ApiKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiKeyStore keys)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? key = Request.Headers["X-Api-Key"];
        var auth = Request.Headers.Authorization.ToString();
        if (key is null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) key = auth[7..].Trim();
        if (string.IsNullOrEmpty(key)) return AuthenticateResult.NoResult();
        if (!key.StartsWith("ost_")) return AuthenticateResult.Fail("Not an Ostrich API key.");
        var k = await keys.FindAsync(key);
        if (k is null) return AuthenticateResult.Fail("Unknown or revoked API key.");
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "api:" + k.KeyId),
            new(ClaimTypes.Name, "api:" + k.Name),
            new(ClaimTypes.GivenName, k.Name),
        };
        claims.AddRange(Roles.Expand([k.Role]).Select(r => new Claim(ClaimTypes.Role, r)));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = 401;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }
}
