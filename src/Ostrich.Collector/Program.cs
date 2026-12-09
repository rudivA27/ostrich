// Ostrich Collector: runs as a Windows service on a SCADA or OPC UA server.
// Phase 0 provides the host only; the OPC UA driver, logging filters, disk
// buffer and batch writer arrive in phase 1.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "Ostrich Collector");
builder.Services.AddHostedService<Ostrich.Collector.HeartbeatService>();
builder.Build().Run();
