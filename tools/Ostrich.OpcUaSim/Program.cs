using Microsoft.Extensions.Logging;
using Ostrich.OpcUaSim;

var options = SimOptions.Parse(args);
using var loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
var (app, server) = await SimServer.StartAsync(options, loggers);
Console.WriteLine($"Ostrich OPC UA simulator: {server.Nodes?.TagCount} tags, updated every {options.RateMs} ms");
foreach (var ep in server.GetEndpoints().Select(e => e.EndpointUrl).Distinct()) Console.WriteLine($"  Endpoint:  {ep}");
Console.WriteLine($"  Security:  None, Sign, SignAndEncrypt (Basic256Sha256 and newer)");
Console.WriteLine($"  Sign-in:   anonymous, or user '{options.User}' / password '{options.Password}'");
Console.WriteLine($"  Tags:      Objects/Plant/Line1..Line{options.Lines}/..., Plant/Static" + (options.Bulk > 0 ? $", Plant/Bulk ({options.Bulk})" : ""));
Console.WriteLine("Press Ctrl+C to stop.");
var done = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
await done.Task;
await app.StopAsync();
