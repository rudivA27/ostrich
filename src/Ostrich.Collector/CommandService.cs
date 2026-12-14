using Ostrich.Collector.OpcUa;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>Carries out requests from the web interface (browsing an OPC UA server for tag import).</summary>
public sealed class CommandService(ServerClient server, SourceManager sources, ILogger<CommandService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (server.Key is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }
                var commands = await server.GetCommandsAsync(stoppingToken);
                foreach (var c in commands) _ = Task.Run(() => RunAsync(c, stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task RunAsync(CollectorCommand cmd, CancellationToken ct)
    {
        CommandResult result;
        try
        {
            var src = sources.Find(cmd.SourceId) ?? throw new InvalidOperationException("This collector does not run that data source (is it enabled and assigned to this collector?).");
            var session = src.Session ?? throw new InvalidOperationException($"Not connected to {src.Config.Endpoint}: {src.Status.Error ?? "connecting"}");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CollectorCommand.Timeout(cmd.Type));
            result = cmd.Type switch
            {
                "browse" => await OpcUaBrowser.BrowseAsync(session, cmd.NodeId, recursive: false, Math.Clamp(cmd.MaxNodes, 1, CollectorCommand.MaxListNodes), cts.Token),
                "browse-tree" => await OpcUaBrowser.BrowseAsync(session, cmd.NodeId, recursive: true, Math.Clamp(cmd.MaxNodes, 1, CollectorCommand.MaxTreeNodes), cts.Token),
                _ => throw new InvalidOperationException($"Unknown command {cmd.Type}"),
            };
        }
        catch (Exception ex)
        {
            logger.LogInformation("Command {Type} failed: {Error}", cmd.Type, ex.Message);
            result = new CommandResult { Error = ex.Message };
        }
        result.Id = cmd.Id;
        try { await server.SendCommandResultAsync(result, ct); }
        catch (Exception ex) { logger.LogWarning("Could not return command result: {Error}", ex.Message); }
    }
}
