using System.Collections.Concurrent;
using System.Threading.Channels;
using Ostrich.Core.Protocol;

namespace Ostrich.Server.Collection;

/// <summary>
/// Passes requests from the web interface to a collector (which polls for them) and waits for the
/// answer. Collectors sit next to the OPC UA servers, so they do the browsing.
/// </summary>
public sealed class CommandBroker
{
    private readonly ConcurrentDictionary<int, Channel<CollectorCommand>> _queues = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<CommandResult>> _pending = new();
    private readonly ConcurrentDictionary<int, DateTime> _lastPoll = new();

    /// <summary>True when the collector polled for commands recently (it is running and connected).</summary>
    public bool IsListening(int collectorId) =>
        _lastPoll.TryGetValue(collectorId, out var t) && DateTime.UtcNow - t < TimeSpan.FromSeconds(40);

    public async Task<CommandResult> SendAsync(int collectorId, CollectorCommand command, TimeSpan timeout, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[command.Id] = tcs;
        try
        {
            await Queue(collectorId).Writer.WriteAsync(command, ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            await using var _ = cts.Token.Register(() => tcs.TrySetResult(new CommandResult
            {
                Id = command.Id,
                Error = IsListening(collectorId)
                    ? "The collector did not answer in time."
                    : "The collector is not connected to this server (is the Ostrich Collector service running and approved?).",
            }));
            return await tcs.Task;
        }
        finally
        {
            _pending.TryRemove(command.Id, out _);
        }
    }

    /// <summary>Long poll from a collector: returns queued commands, waiting up to <paramref name="wait"/>.</summary>
    public async Task<List<CollectorCommand>> TakeAsync(int collectorId, TimeSpan wait, CancellationToken ct)
    {
        _lastPoll[collectorId] = DateTime.UtcNow;
        var q = Queue(collectorId);
        var list = new List<CollectorCommand>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(wait);
        try
        {
            if (await q.Reader.WaitToReadAsync(cts.Token))
                while (q.Reader.TryRead(out var c)) if (_pending.ContainsKey(c.Id)) list.Add(c);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        _lastPoll[collectorId] = DateTime.UtcNow;
        return list;
    }

    public void Complete(CommandResult result)
    {
        if (_pending.TryGetValue(result.Id, out var tcs)) tcs.TrySetResult(result);
    }

    private Channel<CollectorCommand> Queue(int collectorId) =>
        _queues.GetOrAdd(collectorId, _ => Channel.CreateUnbounded<CollectorCommand>());
}
