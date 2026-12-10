using Ostrich.Server.Auth;

namespace Ostrich.Server;

public static class ServerPaths
{
    public static string Version { get; } = typeof(ServerPaths).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>%ProgramData%\Ostrich on Windows; overridable with the DataDirectory setting or OSTRICH_DATA.</summary>
    public static string DataDirectory(IConfiguration config) =>
        config["DataDirectory"] ?? Environment.GetEnvironmentVariable("OSTRICH_DATA")
        ?? (OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ostrich")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ostrich"));
}

/// <summary>Remembers once an account exists, so the first-run check stops hitting the database.</summary>
public sealed class FirstRunState(UserStore users)
{
    private volatile bool _hasUsers;

    public async Task<bool> HasUsersAsync()
    {
        if (_hasUsers) return true;
        return _hasUsers = await users.AnyUsersAsync();
    }
}

/// <summary>Sends every page request to /setup until the first administrator exists.</summary>
public sealed class FirstRunMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext ctx, FirstRunState state)
    {
        var path = ctx.Request.Path;
        bool exempt = path.StartsWithSegments("/setup") || path.StartsWithSegments("/_framework") || path.StartsWithSegments("/_blazor")
                      || path.StartsWithSegments("/health") || path.StartsWithSegments("/api") || Path.HasExtension(path.Value);
        if (!exempt && HttpMethods.IsGet(ctx.Request.Method) && !await state.HasUsersAsync())
        {
            ctx.Response.Redirect("/setup");
            return;
        }
        await next(ctx);
    }
}
