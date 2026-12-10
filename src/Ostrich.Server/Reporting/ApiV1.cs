using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using Ostrich.Server.Auth;
using Ostrich.Server.Data;

namespace Ostrich.Server.Reporting;

/// <summary>
/// REST API, version 1: tags, history, interpolation, aggregates, reports, rollup edits.
/// Callers sign in with an API key (Authorization: Bearer ost_...) or a browser session.
/// Tag names go in "tags" (comma separated) or repeated "tag" parameters. Times are ISO 8601;
/// intervals are "15m", "1h", "1d", "1mo" or PostgreSQL interval text.
/// </summary>
public static partial class ApiV1
{
    private const string Schemes = CookieAuthenticationDefaults.AuthenticationScheme + "," + ApiKeyHandler.SchemeName;

    public static AuthorizeAttribute Role(string role) => new() { Roles = role, AuthenticationSchemes = Schemes };

    public sealed record TagRow(int TagId, string Name, string? Description, string DataType, string SignalType, string? Unit,
        string? Area, bool IsCounter, bool Enabled);
    public sealed record HistoryRow(string Tag, DateTime Ts, double? Value, int Quality, string QualityClass);
    public sealed record PointRow(string Tag, DateTime Ts, double? Value, bool Good);
    public sealed record AggregateRow(string Tag, DateTime Bucket, DateTime BucketEnd, double? Avg, double? Min, double? Max,
        double? First, double? Last, int Count, int GoodCount, double GoodSeconds, double? Total);
    public sealed record ReportRow(string Tag, string? Unit, DateTime Bucket, DateTime BucketEnd, double? Avg, double? Min, double? Max,
        double? Total, double? First, double? Last, int Count, double GoodSeconds, bool IsEdited);
    public sealed record EditRequest(string Tag, string Level, DateTimeOffset Bucket, string Field, double? Value, string Reason, string? Kind);

    public static void MapApiV1(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").WithTags("Ostrich API v1");
        var viewer = Role(Roles.Viewer);

        api.MapGet("/tags", async (string? filter, Db db) =>
        {
            await using var c = await db.OpenAsync();
            var like = string.IsNullOrWhiteSpace(filter) ? "%" : filter.Replace('*', '%');
            return Results.Ok(await c.QueryAsync<TagRow>(@"
                SELECT tag_id, name, description, data_type, signal_type, unit, area, is_counter, enabled
                FROM ostrich.tag WHERE name ILIKE @like ORDER BY name LIMIT 50000", new { like }));
        }).RequireAuthorization(viewer).WithSummary("Tags whose name matches a pattern (* or % as wildcard)");

        api.MapGet("/history", (HttpRequest r, DateTimeOffset from, DateTimeOffset to, Db db) =>
            Query<HistoryRow>(db, "SELECT * FROM ostrich.history(@tags, @from, @to) LIMIT 1000000",
                () => new { tags = Tags(r), from = from.UtcDateTime, to = to.UtcDateTime }))
            .RequireAuthorization(viewer).WithSummary("Stored (raw) values");

        api.MapGet("/interpolated", (HttpRequest r, DateTimeOffset from, DateTimeOffset to, string step, Db db) =>
            Query<PointRow>(db, "SELECT * FROM ostrich.interpolated(@tags, @from, @to, @step::interval) LIMIT 1000000",
                () => new { tags = Tags(r), from = from.UtcDateTime, to = to.UtcDateTime, step = Interval(step) }))
            .RequireAuthorization(viewer).WithSummary("Values at regular steps, interpolated between stored values");

        api.MapGet("/snapshot", (HttpRequest r, DateTimeOffset? at, Db db) =>
            Query<PointRow>(db, "SELECT * FROM ostrich.snapshot(@tags, @at)",
                () => new { tags = Tags(r), at = (at ?? DateTimeOffset.UtcNow).UtcDateTime }))
            .RequireAuthorization(viewer).WithSummary("Value of each tag at one moment (default now)");

        api.MapGet("/aggregate", (HttpRequest r, DateTimeOffset from, DateTimeOffset to, string interval, Db db) =>
            Query<AggregateRow>(db, "SELECT * FROM ostrich.aggregate(@tags, @from, @to, @interval::interval)",
                () => new { tags = Tags(r), from = from.UtcDateTime, to = to.UtcDateTime, interval = Interval(interval) }))
            .RequireAuthorization(viewer).WithSummary("Calculated rollups (time-weighted average, min, max, total...) for any interval");

        api.MapGet("/report", (HttpRequest r, DateTimeOffset from, DateTimeOffset to, string? level, string? layer, Db db) =>
            Query<ReportRow>(db, "SELECT * FROM ostrich.report(@tags, @from, @to, @level, @layer)",
                () => new { tags = Tags(r), from = from.UtcDateTime, to = to.UtcDateTime, level = level ?? "1d", layer = layer ?? "reported" }))
            .RequireAuthorization(viewer).WithSummary("Hourly (1h) or daily (1d) rollups, reported (with corrections) or calculated");

        api.MapGet("/totalise", async (string tag, DateTimeOffset from, DateTimeOffset to, Db db) =>
        {
            try
            {
                await using var c = await db.OpenAsync();
                var total = await c.ExecuteScalarAsync<double?>("SELECT ostrich.totalise(@tag, @from, @to)",
                    new { tag, from = from.UtcDateTime, to = to.UtcDateTime }, commandTimeout: 300);
                return Results.Ok(new { tag, from, to, total });
            }
            catch (PostgresException ex) { return Results.BadRequest(new { error = ex.MessageText }); }
        }).RequireAuthorization(viewer).WithSummary("Counter increase or integral of a rate between two times");

        api.MapGet("/edits", async (string? tag, DateTimeOffset? from, DateTimeOffset? to, ReportRepository reports) =>
            Results.Ok(await reports.GetRecentEditsAsync(tag, from?.UtcDateTime, to?.UtcDateTime, 10_000)))
            .RequireAuthorization(viewer).WithSummary("Every version of every rollup correction");

        api.MapPost("/edits", async (EditRequest req, HttpContext ctx, ReportRepository reports, Db db) =>
        {
            try
            {
                await using var c = await db.OpenAsync();
                var ids = await c.ExecuteScalarAsync<int[]>("SELECT ostrich.tag_ids(@t)", new { t = new[] { req.Tag } });
                if (ids is not { Length: 1 }) return Results.BadRequest(new { error = $"Unknown tag '{req.Tag}'." });
                var id = await reports.AddEditAsync(ctx.User.Identity!.Name!, ids[0], req.Level, req.Bucket.UtcDateTime, req.Field,
                    req.Value, req.Kind ?? (req.Value is null ? "revert" : "edit"), req.Reason);
                return Results.Ok(new { editId = id });
            }
            catch (Exception ex) when (ex is ValidationException or PostgresException)
            {
                return Results.BadRequest(new { error = DbErrors.Describe(ex) });
            }
        }).RequireAuthorization(Role(Roles.RollupEditor)).WithSummary("Correct (or revert) an hourly or daily rollup; needs the Rollup editor role");

        api.MapGet("/status", async (ReportRepository reports, Db db) =>
        {
            var rollups = await reports.GetStatusAsync();
            await using var c = await db.OpenAsync();
            var collectors = await c.QueryAsync(@"
                SELECT c.name, c.state AS approval, s.state, s.reported_at, s.values_per_sec, s.buffer_rows, s.last_error
                FROM ostrich.collector c LEFT JOIN ostrich.collector_status s USING (collector_id) ORDER BY c.name");
            var backup = await c.QueryFirstOrDefaultAsync(@"
                SELECT kind, status, started_at, finished_at, bytes, message FROM ostrich.backup_run ORDER BY run_id DESC LIMIT 1");
            return Results.Ok(new { version = ServerPaths.Version, rollups, collectors, lastBackup = backup });
        }).RequireAuthorization(viewer).WithSummary("Health of rollups, collectors and backups");
    }

    private static async Task<IResult> Query<T>(Db db, string sql, Func<object> args)
    {
        try
        {
            await using var c = await db.OpenAsync();
            return Results.Ok(await c.QueryAsync<T>(sql, args(), commandTimeout: 300));
        }
        catch (PostgresException ex) { return Results.BadRequest(new { error = ex.MessageText }); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    }

    internal static string[] Tags(HttpRequest r)
    {
        var list = new List<string>();
        foreach (var v in r.Query["tag"]) if (!string.IsNullOrWhiteSpace(v)) list.Add(v.Trim());
        foreach (var v in r.Query["tags"])
            if (v is not null) list.AddRange(v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (list.Count == 0) throw new ArgumentException("Give one or more tag names in 'tags' (comma separated) or 'tag'.");
        return list.Distinct().ToArray();
    }

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*(s|sec|m|min|h|hr|d|w|mo|y)$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortInterval();

    [GeneratedRegex(@"^[0-9a-zA-Z :.\-]{1,60}$")]
    private static partial Regex PgInterval();

    /// <summary>"15m" -> "15 minutes"; PostgreSQL interval text passes through.</summary>
    internal static string Interval(string text)
    {
        text = text.Trim();
        var m = ShortInterval().Match(text);
        if (m.Success)
        {
            var unit = m.Groups[2].Value.ToLowerInvariant() switch
            {
                "s" or "sec" => "seconds", "m" or "min" => "minutes", "h" or "hr" => "hours", "d" => "days",
                "w" => "weeks", "mo" => "months", _ => "years",
            };
            return $"{m.Groups[1].Value} {unit}";
        }
        if (!PgInterval().IsMatch(text)) throw new ArgumentException($"Not an interval: '{text}'. Use 15m, 1h, 1d, 1mo or PostgreSQL interval text.");
        return text;
    }
}
