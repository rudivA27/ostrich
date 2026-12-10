using Dapper;
using Ostrich.Server.Data;

namespace Ostrich.Server.Reporting;

/// <summary>One hourly or daily rollup, reported layer (calculated value overridden by edits).</summary>
public sealed class RollupRow
{
    public int TagId { get; set; }
    public DateTime Bucket { get; set; }
    public DateTime BucketEnd { get; set; }
    public double? Avg { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public double? Total { get; set; }
    public double? First { get; set; }
    public double? Last { get; set; }
    public int Count { get; set; }
    public double GoodSeconds { get; set; }
    public bool IsEdited { get; set; }
    public string[]? EditedFields { get; set; }
    public bool HourlyEdits { get; set; }
    public double? CalcAvg { get; set; }
    public double? CalcMin { get; set; }
    public double? CalcMax { get; set; }
    public double? CalcTotal { get; set; }
    /// <summary>The bucket is still open (today, this hour): calculated now from raw data, not editable yet.</summary>
    public bool Partial { get; set; }

    public bool Edited(string field) => EditedFields?.Contains(field) == true || field == "total" && HourlyEdits;

    public double? Get(string field) => field switch
    {
        "avg" => Avg, "min" => Min, "max" => Max, "total" => Total, _ => null,
    };

    public double? Calc(string field) => field switch
    {
        "avg" => CalcAvg, "min" => CalcMin, "max" => CalcMax, "total" => CalcTotal, _ => null,
    };
}

public sealed record EditVersion(long EditId, int TagId, string Tag, string? Unit, string Level, DateTime Bucket, string Field,
    string Kind, double? Value, double? PrevValue, double? CalcValue, string Reason, string EditedBy, DateTime EditedAt);

public sealed record ReviewItem(long EditId, int TagId, string Tag, string? Unit, string Level, DateTime Bucket, string Field,
    double? Value, double? CalcValueThen, double? CalcValueNow, string EditedBy, DateTime EditedAt, string Reason);

public sealed record RollupLevelState(string Level, DateTime? DoneUntil, DateTime UpdatedAt, string? LastError);

public sealed record RollupStatus(IReadOnlyList<RollupLevelState> Levels, long DirtyHours, long ReviewCount, DateTime? FirstData);

public sealed record TagRef(int TagId, string Name, string? Unit, string? Description, bool HasTotal)
{
    /// <summary>Unit of the total: m3 for a flow in m3/h, the unit itself for a counter.</summary>
    public string? TotalUnit => Unit is null ? null : System.Text.RegularExpressions.Regex.Replace(Unit, @"\s*/\s*(h|hr|hrs|hour|hours|uur|min|mins|minute|minutes|s|sec|secs|second|seconds|d|day|days|dag)\s*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public string? UnitFor(string field) => field == "total" ? TotalUnit : Unit;
}

/// <summary>Reads rollups for reports and dashboards, and records rollup corrections.</summary>
public sealed class ReportRepository(Db db)
{
    public static readonly string[] Fields = ["total", "avg", "min", "max"];

    public static string FieldLabel(string f) => f switch
    {
        "avg" => "Average", "min" => "Minimum", "max" => "Maximum", "total" => "Total", _ => f,
    };

    public sealed record Site(string TimeZoneId, TimeZoneInfo Zone, TimeSpan DayStart);

    public async Task<Site> GetSiteAsync()
    {
        await using var c = await db.OpenAsync();
        var (tz, off) = await c.QuerySingleAsync<(string, TimeSpan)>("SELECT ostrich.site_tz(), ostrich.day_offset()");
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(tz, out var z) ? z : TimeZoneInfo.Utc;
        return new Site(tz, zone, off);
    }

    public async Task<List<TagRef>> GetTagRefsAsync(IReadOnlyCollection<int> ids)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<TagRef>(@"
            SELECT tag_id, name, unit, description, is_counter OR ostrich.rate_seconds(unit, rate_period) IS NOT NULL AS has_total
            FROM ostrich.tag WHERE tag_id = ANY(@ids) ORDER BY array_position(@ids, tag_id)", new { ids = ids.ToArray() })).ToList();
    }

    /// <summary>
    /// Reported hourly ("1h") or daily ("1d") rollups between two bucket starts. Buckets not
    /// calculated yet (today, the current hour) are added from raw data and marked Partial.
    /// </summary>
    public async Task<List<RollupRow>> GetRowsAsync(IReadOnlyCollection<int> tagIds, string level, DateTime from, DateTime to, bool includeOpen = true)
    {
        if (level is not ("1h" or "1d")) throw new ArgumentException("level must be 1h or 1d", nameof(level));
        if (tagIds.Count == 0 || to <= from) return [];
        await using var c = await db.OpenAsync();
        var ids = tagIds.ToArray();
        var rows = (await c.QueryAsync<RollupRow>($@"
            SELECT tag_id, bucket, bucket_end, avg, min, max, total, first, last, count, good_seconds, is_edited, edited_fields,
                   {(level == "1d" ? "hourly_edits" : "false AS hourly_edits")}, calc_avg, calc_min, calc_max, calc_total
            FROM ostrich.report_{level} WHERE tag_id = ANY(@ids) AND bucket >= @from AND bucket < @to
            ORDER BY bucket, tag_id", new { ids, from, to }, commandTimeout: 120)).ToList();
        if (!includeOpen) return rows;
        var done = await c.ExecuteScalarAsync<DateTime?>("SELECT done_until FROM ostrich.rollup_state WHERE level = @level", new { level });
        var openFrom = done is { } d && d > from ? d : from;
        var openTo = to < DateTime.UtcNow ? to : DateTime.UtcNow;
        if (openFrom < openTo)
        {
            var width = level == "1h" ? "1 hour" : "1 day";
            var open = await c.QueryAsync<RollupRow>($@"
                SELECT tag_id, bucket, bucket_end, avg, min, max, total, first, last, count, good_seconds,
                       avg AS calc_avg, min AS calc_min, max AS calc_max, total AS calc_total, true AS partial
                FROM ostrich.calc_rollup(@ids, @openFrom, @openTo, interval '{width}', ostrich.site_tz(),
                                         {(level == "1d" ? "ostrich.day_offset()" : "interval '0'")})",
                new { ids, openFrom, openTo }, commandTimeout: 120);
            rows.RemoveAll(r => r.Bucket >= openFrom);
            rows.AddRange(open);
            rows.Sort((a, b) => a.Bucket != b.Bucket ? a.Bucket.CompareTo(b.Bucket) : a.TagId.CompareTo(b.TagId));
        }
        return rows;
    }

    /// <summary>Combines rows into one per key (for example per month): totals add, averages are time-weighted.</summary>
    public static RollupRow Combine(IEnumerable<RollupRow> rows)
    {
        var list = rows.ToList();
        var r = new RollupRow
        {
            TagId = list.FirstOrDefault()?.TagId ?? 0,
            Bucket = list.Count > 0 ? list.Min(x => x.Bucket) : default,
            BucketEnd = list.Count > 0 ? list.Max(x => x.BucketEnd) : default,
            Count = list.Sum(x => x.Count),
            GoodSeconds = list.Sum(x => x.GoodSeconds),
            Min = list.Min(x => x.Min),
            Max = list.Max(x => x.Max),
            Total = list.Any(x => x.Total is not null) ? list.Sum(x => x.Total ?? 0) : null,
            CalcTotal = list.Any(x => x.CalcTotal is not null) ? list.Sum(x => x.CalcTotal ?? 0) : null,
            IsEdited = list.Any(x => x.IsEdited),
            Partial = list.Any(x => x.Partial),
            First = list.OrderBy(x => x.Bucket).FirstOrDefault(x => x.First is not null)?.First,
            Last = list.OrderBy(x => x.Bucket).LastOrDefault(x => x.Last is not null)?.Last,
        };
        var weighted = list.Where(x => x.Avg is not null && x.GoodSeconds > 0).ToList();
        var secs = weighted.Sum(x => x.GoodSeconds);
        r.Avg = secs > 0 ? weighted.Sum(x => x.Avg!.Value * x.GoodSeconds) / secs : null;
        r.EditedFields = list.SelectMany(x => x.EditedFields ?? []).Concat(list.Any(x => x.HourlyEdits) ? ["total"] : []).Distinct().ToArray();
        return r;
    }

    // ---- Edits ---------------------------------------------------------------------------------

    public async Task<List<EditVersion>> GetVersionsAsync(int tagId, string level, DateTime bucket)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<EditVersion>(@"
            SELECT e.edit_id, e.tag_id, t.name AS tag, t.unit, e.level, e.bucket, e.field, e.kind, e.value, e.prev_value,
                   e.calc_value, e.reason, e.edited_by, e.edited_at
            FROM ostrich.rollup_edit e JOIN ostrich.tag t USING (tag_id)
            WHERE e.tag_id = @tagId AND e.level = @level AND e.bucket = @bucket ORDER BY e.edit_id DESC",
            new { tagId, level, bucket })).ToList();
    }

    public async Task<List<EditVersion>> GetRecentEditsAsync(string? search, DateTime? from, DateTime? to, int limit = 500)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<EditVersion>(@"
            SELECT e.edit_id, e.tag_id, t.name AS tag, t.unit, e.level, e.bucket, e.field, e.kind, e.value, e.prev_value,
                   e.calc_value, e.reason, e.edited_by, e.edited_at
            FROM ostrich.rollup_edit e JOIN ostrich.tag t USING (tag_id)
            WHERE (@s::text IS NULL OR t.name ILIKE @s OR e.edited_by ILIKE @s OR e.reason ILIKE @s)
              AND (@from::timestamptz IS NULL OR e.bucket >= @from) AND (@to::timestamptz IS NULL OR e.bucket < @to)
            ORDER BY e.edit_id DESC LIMIT @limit",
            new { s = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%", from, to, limit })).ToList();
    }

    public async Task<List<ReviewItem>> GetReviewAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<ReviewItem>(@"
            SELECT edit_id, tag_id, tag, unit, level, bucket, field, value, calc_value_then, calc_value_now, edited_by, edited_at, reason
            FROM ostrich.rollup_edit_review ORDER BY bucket DESC, tag LIMIT 1000")).ToList();
    }

    /// <summary>
    /// Adds a version: kind "edit" sets a value, "revert" goes back to the calculated value,
    /// "confirm" keeps the value after the calculation underneath changed.
    /// </summary>
    public Task<long> AddEditAsync(string actor, int tagId, string level, DateTime bucket, string field, double? value, string kind, string reason)
    {
        if (level is not ("1h" or "1d")) throw new ValidationException("Only hourly and daily rollups can be corrected.");
        if (!Fields.Contains(field)) throw new ValidationException("Choose total, average, minimum or maximum.");
        if (kind is not ("edit" or "revert" or "confirm")) throw new ValidationException("Unknown kind of change.");
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new ValidationException("Give a reason for the correction (at least 3 characters).");
        if (kind != "revert" && (value is null || double.IsNaN(value.Value) || double.IsInfinity(value.Value))) throw new ValidationException("Enter the corrected value.");
        if (kind == "revert") value = null;
        return db.ChangeAsync(actor, (c, t) => c.ExecuteScalarAsync<long>(@"
            INSERT INTO ostrich.rollup_edit (tag_id, level, bucket, field, value, kind, reason, edited_by)
            VALUES (@tagId, @level, @bucket, @field, @value, @kind, @reason, @actor) RETURNING edit_id",
            new { tagId, level, bucket, field, value, kind, reason = reason.Trim(), actor }, t));
    }

    // ---- Status and recalculation -----------------------------------------------------------

    public async Task<RollupStatus> GetStatusAsync()
    {
        await using var c = await db.OpenAsync();
        var levels = (await c.QueryAsync<RollupLevelState>(
            "SELECT level, done_until, updated_at, last_error FROM ostrich.rollup_state ORDER BY array_position(ARRAY['1m','1h','1d'], level)")).ToList();
        var dirty = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM ostrich.rollup_dirty");
        var review = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM ostrich.rollup_edit_review");
        var first = await c.ExecuteScalarAsync<DateTime?>("SELECT ts FROM ostrich.tag_value ORDER BY ts LIMIT 1");
        return new RollupStatus(levels, dirty, review, first);
    }

    public Task RecalculateAsync(string actor, IReadOnlyCollection<int>? tagIds, DateTime from, string[]? levels = null) =>
        db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
            "SELECT ostrich.request_recalc(@tags::integer[], @from, @levels::text[])",
            new { tags = tagIds?.ToArray(), from, levels = levels ?? ["1m", "1h", "1d"] }, t));
}
