using Ostrich.Collector.OpcUa;
using Ostrich.Core;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>Starts, updates and stops a driver per data source to match the configuration.</summary>
public sealed class SourceManager(ConfigService config, ValuePipeline pipeline, OpcUaApp opcUa, CollectorOptions options,
    ILoggerFactory loggerFactory, ILogger<SourceManager> logger) : IHostedService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, OpcUaSource> _sources = new();
    private CollectorConfig? _pending;
    private bool _stopping;

    public IReadOnlyList<SourceStatus> Statuses
    {
        get { lock (_sources) return _sources.Values.Select(s => s.Status).ToList(); }
    }

    public OpcUaSource? Find(int sourceId)
    {
        lock (_sources) return _sources.GetValueOrDefault(sourceId);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        config.Changed += OnChanged;
        if (config.Current is { } c) OnChanged(c);
        return Task.CompletedTask;
    }

    private void OnChanged(CollectorConfig cfg)
    {
        _pending = cfg;
        _ = Task.Run(ApplyPendingAsync);
    }

    private async Task ApplyPendingAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var cfg = Interlocked.Exchange(ref _pending, null);
            if (cfg is null || _stopping) return;
            var wanted = cfg.Enabled
                ? cfg.Sources.Where(s => s.Enabled && s.Kind == "opcua").ToDictionary(s => s.SourceId)
                : [];

            // Filters first: new tags must exist in the pipeline before values arrive.
            pipeline.Configure(wanted.Values.SelectMany(s => s.Tags));

            List<OpcUaSource> stop;
            lock (_sources) stop = _sources.Values.Where(s => !wanted.TryGetValue(s.Config.SourceId, out var w) || OpcUaSource.NeedsReconnect(s.Config, w)).ToList();
            foreach (var s in stop)
            {
                logger.LogInformation("Stopping source {Source}", s.Config.Name);
                await s.StopAsync(wanted.ContainsKey(s.Config.SourceId) ? null : StatusCode.BadNoCommunication);
                await s.DisposeAsync();
                lock (_sources) _sources.Remove(s.Config.SourceId);
            }
            foreach (var w in wanted.Values)
            {
                OpcUaSource? existing;
                lock (_sources) existing = _sources.GetValueOrDefault(w.SourceId);
                if (existing is not null)
                {
                    existing.UpdateTags(w);
                    continue;
                }
                logger.LogInformation("Starting source {Source} ({Endpoint}, {Tags} tags)", w.Name, w.Endpoint, w.Tags.Count);
                var src = new OpcUaSource(w, opcUa, pipeline, loggerFactory.CreateLogger($"Ostrich.Collector.Source"));
                lock (_sources) _sources[w.SourceId] = src;
                src.Start();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not apply the configuration");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        config.Changed -= OnChanged;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _stopping = true;
            List<OpcUaSource> all;
            lock (_sources) all = _sources.Values.ToList();
            await Task.WhenAll(all.Select(s => s.StopAsync(null)));
            // Store the held values, then mark the gap until the collector runs again.
            pipeline.FlushAll();
            if (options.WriteShutdownMarkers)
                pipeline.MarkNoData(all.SelectMany(s => s.Config.Tags.Select(t => t.TagId)), DateTimeOffset.UtcNow, StatusCode.BadShutdown);
            foreach (var s in all) await s.DisposeAsync();
            lock (_sources) _sources.Clear();
        }
        finally
        {
            pipeline.Complete();
            _gate.Release();
        }
    }
}
