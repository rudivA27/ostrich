using Microsoft.AspNetCore.Http.Features;
using System.Text.Json;
using Ostrich.Core.Protocol;
using Ostrich.Server.Data;

namespace Ostrich.Server.Collection;

/// <summary>HTTP API used by Ostrich Collector services (not by people).</summary>
public static class CollectorEndpoints
{
    private const string CollectorIdItem = "ostrich.collectorId";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> RefusedLog = new();

    public static void MapCollectorApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/collector").DisableAntiforgery();

        api.MapPost("/enrol", async (EnrolRequest req, CollectorRegistry registry, HttpContext ctx) =>
        {
            try
            {
                return Results.Json(await registry.EnrolAsync(req, ctx.Connection.RemoteIpAddress?.ToString()), CollectorApi.Json);
            }
            catch (EnrolConflictException ex)
            {
                var k = $"enrol:{req.Name}:{ctx.Connection.RemoteIpAddress}";
                if (RefusedLog.TryGetValue(k, out var logged) is false || DateTime.UtcNow - logged > TimeSpan.FromMinutes(10))
                {
                    RefusedLog[k] = DateTime.UtcNow;
                    ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Ostrich.Server.Collection.CollectorApi")
                        .LogWarning("Collector {Name} at {Address} tried to enrol again: {Message}", req.Name, ctx.Connection.RemoteIpAddress, ex.Message);
                }
                return Results.Text(ex.Message, statusCode: 409);
            }
            catch (ValidationException ex) { return Results.Text(ex.Message, statusCode: 400); }
        });

        // Everything else needs an approved collector key (config also answers pending collectors with 403 + a message).
        var authed = api.MapGroup("").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var registry = http.RequestServices.GetRequiredService<CollectorRegistry>();
            var header = http.Request.Headers.Authorization.ToString();
            var prefix = CollectorApi.AuthScheme + " ";
            var (result, id, state) = await registry.AuthenticateAsync(header.StartsWith(prefix, StringComparison.Ordinal) ? header[prefix.Length..] : null);
            switch (result)
            {
                case CollectorRegistry.AuthResult.Unknown:
                    var from = http.Connection.RemoteIpAddress?.ToString() ?? "?";
                    if (RefusedLog.TryGetValue(from, out var logged) is false || DateTime.UtcNow - logged > TimeSpan.FromMinutes(10))
                    {
                        RefusedLog[from] = DateTime.UtcNow;
                        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Ostrich.Server.Collection.CollectorApi")
                            .LogWarning("Refused a collector at {Address}: unknown key for collector id {Id}. It will enrol again and needs approval on the Collectors page.", from, id);
                    }
                    return Results.Text("Unknown collector key: enrol again.", statusCode: 401);
                case CollectorRegistry.AuthResult.NotApproved:
                    return Results.Text(state == "rejected"
                        ? "This collector was rejected on the Collectors page of the Ostrich web interface."
                        : "Waiting for an engineer to approve this collector on the Collectors page of the Ostrich web interface.", statusCode: 403);
            }
            http.Items[CollectorIdItem] = id;
            return await next(ctx);
        });

        authed.MapGet("/config", async (long? revision, HttpContext ctx, CollectorRegistry registry) =>
        {
            if (revision is { } r && r == await registry.RevisionAsync()) return Results.StatusCode(304);
            return Results.Json(await registry.BuildConfigAsync(Id(ctx)), CollectorApi.Json);
        });

        authed.MapPost("/values", async (HttpContext ctx, ValueWriter writer, CancellationToken ct) =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ct);
            ms.Position = 0;
            List<Ostrich.Core.TagValue> values;
            try { values = ValueBatchCodec.Read(ms); }
            catch (InvalidDataException ex) { return Results.Text(ex.Message, statusCode: 400); }
            var written = await writer.WriteAsync(values, ct);
            return Results.Json(new { received = values.Count, written });
        });

        authed.MapPost("/status", async (HttpContext ctx, CollectorRegistry registry) =>
        {
            var report = await JsonSerializer.DeserializeAsync<CollectorStatusReport>(ctx.Request.Body, CollectorApi.Json);
            if (report is null) return Results.BadRequest();
            await registry.SaveStatusAsync(Id(ctx), report);
            return Results.NoContent();
        });

        authed.MapGet("/commands", async (HttpContext ctx, CommandBroker broker, CancellationToken ct) =>
            Results.Json(await broker.TakeAsync(Id(ctx), TimeSpan.FromSeconds(25), ct), CollectorApi.Json));

        authed.MapPost("/commands/{id:guid}", async (Guid id, HttpContext ctx, CommandBroker broker) =>
        {
            // A whole-server browse (tens of thousands of values) is larger than Kestrel's 30 MB default.
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 512L * 1024 * 1024;
            var result = await JsonSerializer.DeserializeAsync<CommandResult>(ctx.Request.Body, CollectorApi.Json);
            if (result is null) return Results.BadRequest();
            result.Id = id;
            broker.Complete(result);
            return Results.NoContent();
        });
    }

    private static int Id(HttpContext ctx) => (int)ctx.Items[CollectorIdItem]!;
}
