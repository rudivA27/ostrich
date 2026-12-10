// Ostrich Server: configuration UI, API and background services, hosted as a
// Windows service on the site server.
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Ostrich.Server;
using Ostrich.Server.Auth;
using Ostrich.Server.Collection;
using Ostrich.Server.Components;
using Ostrich.Server.Data;
using Ostrich.Server.Reporting;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService(o => o.ServiceName = "Ostrich Server");

// Site settings written by the installer (database connection, port) live in
// %ProgramData%\Ostrich\server.json and override appsettings.json.
var dataDir = ServerPaths.DataDirectory(builder.Configuration);
builder.Configuration.AddJsonFile(Path.Combine(dataDir, "server.json"), optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables("OSTRICH_");

var connectionString = builder.Configuration.GetConnectionString("Ostrich");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        $"No database connection configured. Set ConnectionStrings:Ostrich in {Path.Combine(dataDir, "server.json")} " +
        "or the OSTRICH_ConnectionStrings__Ostrich environment variable.");
}
var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
dataSourceBuilder.ConnectionStringBuilder.ApplicationName ??= "Ostrich Server";
builder.Services.AddSingleton(dataSourceBuilder.Build());
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<ConfigRepository>();
builder.Services.AddSingleton<TagCsv>();
builder.Services.AddSingleton<UserStore>();
builder.Services.AddSingleton<FirstRunState>();
builder.Services.AddSingleton<CollectorRegistry>();
builder.Services.AddSingleton<ValueWriter>();
builder.Services.AddSingleton<CommandBroker>();
builder.Services.AddSingleton<HistoryRepository>();
builder.Services.AddSingleton<ReportRepository>();
builder.Services.AddSingleton<CalcTagRepository>();
builder.Services.AddSingleton<ApiKeyStore>();
builder.Services.AddSingleton<SqlLoginStore>();
builder.Services.AddSingleton<BackupRepository>();
builder.Services.AddSingleton<RollupService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RollupService>());
builder.Services.AddOpenApi("v1");
builder.Services.AddRequestDecompression();
Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;

// Keep sign-in cookies valid across restarts.
var keys = builder.Services.AddDataProtection().SetApplicationName("Ostrich")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")));
if (OperatingSystem.IsWindows()) keys.ProtectKeysWithDpapi(protectToLocalMachine: true);

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/account/login";
        o.LogoutPath = "/account/logout";
        o.AccessDeniedPath = "/account/denied";
        o.Cookie.Name = "ostrich.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        o.Events.OnValidatePrincipal = UserPrincipal.ValidateAsync;
        // API calls get 401/403 instead of a redirect to the sign-in page.
        o.Events.OnRedirectToLogin = ctx => RedirectOrStatus(ctx, 401);
        o.Events.OnRedirectToAccessDenied = ctx => RedirectOrStatus(ctx, 403);
    })
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyHandler>(ApiKeyHandler.SchemeName, null);
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/error", createScopeForErrors: true);
// Friendly error pages for people; plain status codes for API clients.
app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/api"), a => a.UseStatusCodePagesWithReExecute("/not-found"));
app.UseRequestDecompression();
app.UseMiddleware<FirstRunMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapGet("/health", async (NpgsqlDataSource ds) =>
{
    try
    {
        await using var cmd = ds.CreateCommand("SELECT 1");
        await cmd.ExecuteScalarAsync();
        return Results.Ok(new { status = "ok", database = "ok", version = ServerPaths.Version });
    }
    catch (Exception ex)
    {
        return Results.Json(new { status = "degraded", database = ex.Message, version = ServerPaths.Version }, statusCode: 503);
    }
});

app.MapPost("/account/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("/account/login");
});

var engineer = new Microsoft.AspNetCore.Authorization.AuthorizeAttribute { Roles = Roles.Engineer };
app.MapGet("/export/tags.csv", async (TagCsv csv) =>
    Results.File(System.Text.Encoding.UTF8.GetBytes(await csv.ExportAsync()), "text/csv", $"ostrich-tags-{DateTime.Now:yyyyMMdd-HHmm}.csv"))
    .RequireAuthorization(engineer);
app.MapGet("/export/tags-template.csv", () =>
    Results.File(System.Text.Encoding.UTF8.GetBytes(TagCsv.Template()), "text/csv", "ostrich-tags-template.csv"))
    .RequireAuthorization(engineer);

app.MapCollectorApi();
app.MapHistoryApi();
app.MapApiV1();
app.MapReportExports();
app.MapOpenApi("/api/{documentName}/openapi.json");

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Logger.LogInformation("Ostrich Server {Version} starting; data directory {DataDir}", ServerPaths.Version, dataDir);
await SiteDefaults.ApplyAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), app.Logger);
app.Run();

static Task RedirectOrStatus(Microsoft.AspNetCore.Authentication.RedirectContext<CookieAuthenticationOptions> ctx, int status)
{
    if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        ctx.Response.StatusCode = status;
        return Task.CompletedTask;
    }
    ctx.Response.Redirect(ctx.RedirectUri);
    return Task.CompletedTask;
}

public partial class Program;
