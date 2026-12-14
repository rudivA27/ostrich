// Ostrich Collector: a Windows service on a SCADA or OPC UA server. It enrols with the Ostrich
// Server, pulls its configuration, subscribes to OPC UA tags, filters values (exception +
// swinging-door compression), and uploads them, buffering on disk while the server is unreachable.
using Ostrich.Collector;
using Ostrich.Collector.OpcUa;

// Diagnostics from a command prompt: Ostrich.Collector.exe status | test | help
if (Cli.IsCommand(args))
{
    var cliConfig = new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
        .AddJsonFile(Path.Combine(CollectorOptions.DefaultDataDirectory, "collector.json"), optional: true)
        .AddEnvironmentVariables("OSTRICH_")
        .Build();
    return await Cli.RunAsync(args, cliConfig.GetSection("Collector").Get<CollectorOptions>() ?? new CollectorOptions(), Console.Out);
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "Ostrich Collector");
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(60));

// Installer-written settings: %ProgramData%\Ostrich\collector.json.
builder.Configuration.AddJsonFile(Path.Combine(CollectorOptions.DefaultDataDirectory, "collector.json"), optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables("OSTRICH_");
var options = builder.Configuration.GetSection("Collector").Get<CollectorOptions>() ?? new CollectorOptions();
Directory.CreateDirectory(options.CollectorDirectory);

// Daily log files next to the setup logs; the Event Log gets warnings and errors only.
// ClearProviders drops the stock Event Log provider AddWindowsService adds (source
// "Ostrich.Collector"): a failed Event Log write there throws and stops the service.
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddProvider(new FileLoggerProvider(Cli.LogDirectory(options), "collector"));
if (OperatingSystem.IsWindows())
{
    builder.Logging.AddProvider(new SafeEventLogProvider("Ostrich Collector"));
}

builder.Services.AddSingleton(options);
builder.Services.AddSingleton<CollectorState>();
builder.Services.AddSingleton<KeyStore>();
builder.Services.AddSingleton<ServerClient>();
builder.Services.AddSingleton<DiskBuffer>();
builder.Services.AddSingleton<ValuePipeline>();
builder.Services.AddSingleton<OpcUaApp>();
builder.Services.AddSingleton<ConfigService>();
builder.Services.AddSingleton<SourceManager>();
builder.Services.AddSingleton<StatusReporter>();

// Hosted services stop in reverse order: drivers stop (and write shutdown markers) before the uploader.
builder.Services.AddHostedService<Uploader>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ConfigService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<SourceManager>());
builder.Services.AddHostedService<PipelineTicker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StatusReporter>());
builder.Services.AddHostedService<CommandService>();

var host = builder.Build();
host.Services.GetRequiredService<ILogger<Program>>().LogInformation(
    "Ostrich Collector {Version} '{Name}' starting; server {Server}; data {Dir}", CollectorInfo.Version, options.Name, options.ServerUrl, options.CollectorDirectory);
await host.RunAsync();
return 0;

public partial class Program;
