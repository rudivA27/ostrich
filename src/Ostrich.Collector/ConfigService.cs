using System.Security.Cryptography;
using System.Text.Json;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>
/// Enrols the collector with the server (an engineer approves it in the web interface), then keeps
/// its configuration current. The last configuration is cached on disk (DPAPI-protected on Windows),
/// so the collector keeps collecting after a restart even when the server is down.
/// </summary>
public sealed class ConfigService(ServerClient server, KeyStore keys, CollectorOptions options, CollectorState state,
    ILogger<ConfigService> logger) : BackgroundService
{
    private static readonly byte[] Entropy = "Ostrich.Collector.Config"u8.ToArray();

    public CollectorConfig? Current { get; private set; }

    /// <summary>Raised (on the config thread) when a new configuration arrives.</summary>
    public event Action<CollectorConfig>? Changed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (LoadCache() is { } cached)
        {
            logger.LogInformation("Starting with cached configuration revision {Revision} ({Sources} sources)", cached.Revision, cached.Sources.Count);
            Apply(cached);
        }

        var key = keys.Load();
        if (key is not null && Same(key.ServerUrl, server.BaseAddress.ToString())) server.Key = key;
        else if (key is not null) logger.LogInformation("Server address changed to {Url}; enrolling again", server.BaseAddress);

        string? lastProblem = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = options.ConfigPollInterval;
            try
            {
                if (server.Key is null)
                {
                    var r = await server.EnrolAsync(stoppingToken);
                    server.Key = new CollectorKey(r.CollectorId, r.Key, server.BaseAddress.ToString());
                    keys.Save(server.Key);
                    logger.LogInformation("Enrolled with {Url} as collector {Id}: {Message}", server.BaseAddress, r.CollectorId, r.Message);
                }

                var cfg = await server.GetConfigAsync(Current?.Revision ?? -1, stoppingToken);
                state.RecordServerContact();
                state.Approved = true;
                state.ConfigError = null;
                if (lastProblem is not null) logger.LogInformation("Connected to the Ostrich Server at {Url}", server.BaseAddress);
                lastProblem = null;
                if (cfg is not null)
                {
                    logger.LogInformation("Configuration revision {Revision}: {Sources} sources, {Tags} tags",
                        cfg.Revision, cfg.Sources.Count, cfg.Sources.Sum(s => s.Tags.Count));
                    SaveCache(cfg);
                    Apply(cfg);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (CollectorNotApprovedException ex)
            {
                state.RecordServerContact();
                state.Approved = false;
                state.ConfigError = ex.Message;
                if (ex.KeyInvalid)
                {
                    keys.Delete();
                    server.Key = null;
                }
                delay = TimeSpan.FromSeconds(5);
                Report(ref lastProblem, ex.Message);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                state.RecordServerContact();
                state.ConfigError = ex.Message;
                delay = TimeSpan.FromSeconds(60);
                Report(ref lastProblem, ex.Message);
            }
            catch (Exception ex)
            {
                state.ConfigError = $"Cannot reach the Ostrich Server at {server.BaseAddress}: {ConnectionProblem.Explain(ex, server.BaseAddress)}";
                Report(ref lastProblem, state.ConfigError);
            }
            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Report(ref string? last, string problem)
    {
        if (problem != last) logger.LogWarning("{Problem}", problem);
        last = problem;
    }

    private void Apply(CollectorConfig cfg)
    {
        Current = cfg;
        try { Changed?.Invoke(cfg); }
        catch (Exception ex) { logger.LogError(ex, "Applying configuration revision {Revision} failed", cfg.Revision); }
    }

    private static bool Same(string a, string b) =>
        string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private CollectorConfig? LoadCache()
    {
        try
        {
            if (!File.Exists(options.ConfigCacheFile)) return null;
            var bytes = File.ReadAllBytes(options.ConfigCacheFile);
            if (OperatingSystem.IsWindows()) bytes = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.LocalMachine);
            return JsonSerializer.Deserialize<CollectorConfig>(bytes, CollectorApi.Json);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Ignoring unreadable configuration cache");
            return null;
        }
    }

    private void SaveCache(CollectorConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(options.CollectorDirectory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(cfg, CollectorApi.Json);
            if (OperatingSystem.IsWindows()) bytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.LocalMachine);
            var tmp = options.ConfigCacheFile + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, options.ConfigCacheFile, overwrite: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not cache the configuration");
        }
    }
}
