using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Ostrich.Server.Auth;

/// <summary>Builds the signed-in principal and keeps it in step with the account (disabled, roles changed).</summary>
public static class UserPrincipal
{
    public const string MustChangePasswordClaim = "ostrich:must_change_password";

    public static ClaimsPrincipal Create(AppUser u)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, u.UserId.ToString()),
            new(ClaimTypes.Name, u.Username),
            new(ClaimTypes.GivenName, string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName),
            new("ostrich:stamp", u.UpdatedAt.Ticks.ToString()),
        };
        claims.AddRange(Roles.Expand(u.Roles).Select(r => new Claim(ClaimTypes.Role, r)));
        if (u.MustChangePassword) claims.Add(new Claim(MustChangePasswordClaim, "true"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    public static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        var store = ctx.HttpContext.RequestServices.GetRequiredService<UserStore>();
        if (!int.TryParse(ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) || await store.GetAsync(id) is not { Enabled: true } u)
        {
            ctx.RejectPrincipal();
            return;
        }
        if (ctx.Principal!.FindFirstValue("ostrich:stamp") != u.UpdatedAt.Ticks.ToString())
        {
            ctx.ReplacePrincipal(Create(u));
            ctx.ShouldRenew = true;
        }
    }

    public static int UserId(this ClaimsPrincipal p) => int.Parse(p.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
