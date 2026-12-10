using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>Reports the collector's health to the server every few seconds (shown on the Collectors page).</summary>
public sealed class StatusReporter(ServerClient server, ConfigService config, SourceManager sources, ValuePipeline pipeline,
    DiskBuffer buffer, CollectorState state, CollectorOptions options, ILogger<StatusReporter> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long lastReceived = pipeline.Received, lastStored = pipeline.Stored;
        var lastAt = DateTimeOffset.UtcNow;
        var lastLog = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(options.StatusInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var now = DateTimeOffset.UtcNow;
                var secs = Math.Max(0.001, (now - lastAt).TotalSeconds);
                long rec = pipeline.Received, sto = pipeline.Stored;
                var report = Build((rec - lastReceived) / secs, (sto - lastStored) / secs);
                lastReceived = rec; lastStored = sto; lastAt = now;

                if (now - lastLog >= TimeSpan.FromMinutes(5))
                {
                    lastLog = now;
                    logger.LogInformation("Status {State}: {Rate:N0} values/s received, {Stored:N1}/s stored, buffer {Rows:N0} values, {Error}",
                        report.State, report.ValuesPerSec, report.StoredPerSec, report.BufferRows, report.LastError ?? "no errors");
                }
                if (server.Key is null) continue;
                try { await server.SendStatusAsync(report, stoppingToken); }
                catch (Exception) when (!stoppingToken.IsCancellationRequested) { /* the uploader reports connection problems */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    public CollectorStatusReport Build(double received, double stored)
    {
        var srcs = sources.Statuses.ToList();
        var error = state.ConfigError ?? state.UploadError ?? buffer.LastError
                    ?? srcs.Where(s => s.Error is not null).Select(s => $"{s.Name}: {s.Error}").FirstOrDefault();
        return new CollectorStatusReport
        {
            State = error is null && srcs.All(s => s.State == "connected") ? "running" : "degraded",
            Version = CollectorInfo.Version,
            Host = Environment.MachineName,
            ConfigRevision = config.Current?.Revision ?? 0,
            ValuesPerSec = Math.Round(received, 1),
            StoredPerSec = Math.Round(stored, 1),
            BufferRows = buffer.Rows,
            BufferBytes = buffer.Bytes,
            BufferCapacityBytes = buffer.CapacityBytes,
            LastError = error,
            Sources = srcs,
        };
    }
}
