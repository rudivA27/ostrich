namespace Ostrich.Collector;

/// <summary>Placeholder background service that proves the host runs as a service.</summary>
public sealed class HeartbeatService(ILogger<HeartbeatService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            logger.LogInformation("Ostrich Collector {Version} running", typeof(HeartbeatService).Assembly.GetName().Version);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
