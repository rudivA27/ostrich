using System.Text.Json;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>
/// Reports the collector's health to the server every few seconds (shown on the Collectors page),
/// and writes the same report to <c>collector\status.json</c> on this computer, so
/// <c>Ostrich.Collector.exe status</c> works even when the server cannot be reached.
/// </summary>
public sealed class StatusReporter(ServerClient server, ConfigService config, SourceManager sources, ValuePipeline pipeline,
    DiskBuffer buffer, CollectorState state, CollectorOptions options, ILogger<StatusReporter> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long lastReceived = pipeline.Received, lastStored = pipeline.Stored;
        var lastAt = DateTimeOffset.UtcNow;
        var lastLog = DateTimeOffset.MinValue;
        string? lastError = null;
        WriteLocal(Build(0, 0));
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
                WriteLocal(report);

                if (now - lastLog >= TimeSpan.FromMinutes(5) || report.LastError != lastError)
                {
                    lastLog = now;
                    lastError = report.LastError;
                    logger.LogInformation(
                        "Status {State}: {Rate:N0} values/s received, {Stored:N1}/s stored; buffer {Rows:N0} values in {Files} files ({Bytes:N0} bytes, oldest {Oldest}); last upload {LastUpload}; {Error}",
                        report.State, report.ValuesPerSec, report.StoredPerSec, report.BufferRows, report.BufferFiles, report.BufferBytes,
                        report.BufferOldest?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "-",
                        report.LastUpload?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "never",
                        report.LastError ?? "no errors");
                }
                if (server.Key is null) continue;
                try
                {
                    await server.SendStatusAsync(report, stoppingToken);
                    state.RecordServerContact();
                }
                catch (Exception) when (!stoppingToken.IsCancellationRequested) { /* the uploader reports connection problems */ }
            }
        }
        catch (OperationCanceledException) { }
        var final = Build(0, 0);
        final.State = "stopped";
        WriteLocal(final);
    }

    public CollectorStatusReport Build(double received, double stored)
    {
        var srcs = sources.Statuses.ToList();
        string? error; DateTimeOffset? errorAt;
        if (state.ConfigError is { } ce) (error, errorAt) = (ce, state.ConfigErrorAt);
        else if (state.UploadError is { } ue) (error, errorAt) = (ue, state.UploadErrorAt);
        else if (buffer.LastError is { } be) (error, errorAt) = (be, null);
        else (error, errorAt) = (srcs.Where(s => s.Error is not null).Select(s => $"{s.Name}: {s.Error}").FirstOrDefault(), null);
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
            BufferFiles = buffer.Segments,
            BufferOldest = buffer.Oldest,
            LastError = error,
            LastErrorAt = errorAt,
            LastUpload = state.LastUpload,
            LastServerContact = state.LastServerContact,
            UploadFailures = state.UploadFailures,
            UploadedValues = state.Uploaded,
            DroppedValues = state.Dropped,
            StartedAt = state.StartedAt,
            ServerUrl = server.BaseAddress.ToString(),
            CollectorId = server.Key?.CollectorId,
            Sources = srcs,
        };
    }

    /// <summary>Path of the local status file read by <c>Ostrich.Collector.exe status</c>.</summary>
    public static string StatusFile(CollectorOptions options) => Path.Combine(options.CollectorDirectory, "status.json");

    private void WriteLocal(CollectorStatusReport report)
    {
        try
        {
            var path = StatusFile(options);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(new LocalStatus(DateTimeOffset.UtcNow, report), LocalStatus.Json));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not write the local status file");
        }
    }
}

/// <summary>Contents of collector\status.json.</summary>
public sealed record LocalStatus(DateTimeOffset WrittenAt, CollectorStatusReport Report)
{
    public static readonly JsonSerializerOptions Json = new(CollectorApi.Json) { WriteIndented = true };
}
