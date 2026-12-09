// Ostrich Server: API, admin UI back end and background services, hosted as a
// Windows service on the site server. Phase 0 provides the host and a health
// endpoint; the API arrives in phase 2.
var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService(o => o.ServiceName = "Ostrich Server");

var app = builder.Build();
app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    version = typeof(Program).Assembly.GetName().Version?.ToString(),
}));
app.Run();
