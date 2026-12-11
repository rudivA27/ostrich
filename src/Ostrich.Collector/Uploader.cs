using Ostrich.Core;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>
/// Sends stored values to the Ostrich Server in batches. When the server cannot be reached the
/// batches go to the <see cref="DiskBuffer"/>; while the buffer holds data, new batches are added
/// to it as well and the buffer is drained oldest first, so nothing is lost or reordered.
/// </summary>
public sealed class Uploader(ValuePipeline pipeline, DiskBuffer buffer, ServerClient server, CollectorOptions options,
    CollectorState state, ILogger<Uploader> logger) : BackgroundService
{
    private DateTimeOffset _retryAt = DateTimeOffset.MinValue;
    private int _failures;
    private bool _draining;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<TagValue>(options.BatchSize);
        var reader = pipeline.Output;
        var drain = Task.Run(() => DrainLoopAsync(stoppingToken), CancellationToken.None);
        // On stop, wait for the drivers' final values (shutdown markers), but not forever.
        using var hardStop = new CancellationTokenSource();
        using var reg = stoppingToken.Register(() => hardStop.CancelAfter(TimeSpan.FromSeconds(15)));
        try
        {
            while (await WaitAsync(reader, hardStop.Token))
            {
                // Collect for up to BatchDelay (or until the batch is full).
                var until = DateTimeOffset.UtcNow + options.BatchDelay;
                while (batch.Count < options.BatchSize)
                {
                    while (batch.Count < options.BatchSize && reader.TryRead(out var v)) batch.Add(v);
                    if (batch.Count >= options.BatchSize) break;
                    var wait = until - DateTimeOffset.UtcNow;
                    if (wait <= TimeSpan.Zero) break;
                    using var cts = new CancellationTokenSource(wait);
                    try { if (!await reader.WaitToReadAsync(cts.Token)) break; }
                    catch (OperationCanceledException) { break; }
                }
                if (batch.Count > 0) await SendOrBufferAsync(batch, stoppingToken);
                batch.Clear();
            }
        }
        finally
        {
            while (reader.TryRead(out var v)) batch.Add(v);
            if (batch.Count > 0) await SendOrBufferAsync(batch, stoppingToken);
            await drain.ConfigureAwait(false);
        }
    }

    private static async Task<bool> WaitAsync(System.Threading.Channels.ChannelReader<TagValue> reader, CancellationToken ct)
    {
        try { return await reader.WaitToReadAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task SendOrBufferAsync(List<TagValue> batch, CancellationToken stoppingToken)
    {
        var data = ValueBatchCodec.Encode(batch);
        // Keep order: while older data waits on disk (or the server is down), new data joins it.
        if (buffer.IsEmpty && DateTimeOffset.UtcNow >= _retryAt && !stoppingToken.IsCancellationRequested && server.Key is not null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                await server.SendValuesAsync(data, cts.Token);
                state.RecordUpload(batch.Count);
                _failures = 0;
                return;
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }
        if (!buffer.Append(data, batch.Count))
        {
            state.RecordDropped(batch.Count);
            logger.LogError("{Error}", buffer.LastError);
        }
    }

    private async Task DrainLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var wait = _retryAt - DateTimeOffset.UtcNow;
                if (buffer.IsEmpty || server.Key is null) wait = TimeSpan.FromSeconds(1);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait < TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1), stoppingToken);
                    continue;
                }
                var seg = buffer.PeekOldest();
                if (seg is null) continue;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cts.CancelAfter(TimeSpan.FromSeconds(60));
                await server.SendValuesAsync(seg.Value.Data, cts.Token);
                buffer.Remove(seg.Value.Seq);
                state.RecordUpload(seg.Value.Rows);
                if (_failures > 0) logger.LogInformation("Server reachable again after {Failures} failed attempts; sending {Rows:N0} buffered values", _failures, buffer.Rows);
                if (buffer.IsEmpty && _draining) logger.LogInformation("Disk buffer is empty: all buffered values have been sent");
                _draining = !buffer.IsEmpty;
                _failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }
    }

    private void Failed(Exception ex)
    {
        _failures++;
        var delay = TimeSpan.FromSeconds(Math.Min(10, Math.Pow(2, Math.Min(_failures, 4))));
        _retryAt = DateTimeOffset.UtcNow + delay;
        var problem = ConnectionProblem.Explain(ex, server.BaseAddress);
        state.RecordUploadFailure(problem);
        // A refusal (401/403/409) is still an answer from the server.
        if (ex is CollectorNotApprovedException) state.RecordServerContact();
        if (_failures == 1 || _failures % 60 == 0)
            logger.LogWarning("Cannot upload values to {Server} ({Error}); buffering on disk ({Rows:N0} values waiting), retry in {Delay}s",
                server.BaseAddress, problem, buffer.Rows, delay.TotalSeconds);
    }
}
