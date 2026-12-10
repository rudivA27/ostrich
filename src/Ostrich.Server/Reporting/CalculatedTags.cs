using System.Data;
using Dapper;
using Npgsql;

namespace Ostrich.Server.Reporting;

/// <summary>One version of a calculated tag's formula.</summary>
public sealed class FormulaVersion
{
    public long FormulaId { get; set; }
    public int TagId { get; set; }
    public int Version { get; set; }
    public string Formula { get; set; } = "";
    public string Result { get; set; } = "total";
    public int[] Inputs { get; set; } = [];
    public DateTime? ValidFrom { get; set; }
    public string Reason { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }

    private Formula? _parsed;
    public Formula Parsed => _parsed ??= Reporting.Formula.Parse(Formula);
}

/// <summary>
/// All calculated tags and their formula versions, plus what is needed to evaluate them: tag
/// names (and old names) to ids and each input's default field.
/// </summary>
public sealed class CalcCatalog
{
    public Dictionary<int, List<FormulaVersion>> Tags { get; } = [];
    public Dictionary<string, int> NameToId { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Input tags whose default field is the total (counters, rates, total-type calculated tags).</summary>
    public HashSet<int> TotalTags { get; } = [];

    public bool IsCalc(int tagId) => Tags.ContainsKey(tagId);

    public static async Task<CalcCatalog> LoadAsync(NpgsqlConnection c, IDbTransaction? tx = null, bool always = false)
    {
        var cat = new CalcCatalog();
        foreach (var f in await c.QueryAsync<FormulaVersion>(
                     "SELECT formula_id, tag_id, version, formula, result, inputs, valid_from, reason, created_by, created_at FROM ostrich.tag_formula ORDER BY tag_id, version", transaction: tx))
        {
            if (!cat.Tags.TryGetValue(f.TagId, out var list)) cat.Tags[f.TagId] = list = [];
            list.Add(f);
        }
        if (cat.Tags.Count == 0 && !always) return cat;
        foreach (var (name, id) in await c.QueryAsync<(string, int)>(
                     "SELECT alias, tag_id FROM ostrich.tag_alias UNION ALL SELECT name, tag_id FROM ostrich.tag", transaction: tx))
            cat.NameToId[name] = id; // names win over aliases (they come last)
        foreach (var id in await c.QueryAsync<int>(
                     "SELECT tag_id FROM ostrich.tag WHERE is_counter OR ostrich.rate_seconds(unit, rate_period) IS NOT NULL", transaction: tx))
            cat.TotalTags.Add(id);
        foreach (var (id, list) in cat.Tags)
            if (list[^1].Result == "total") cat.TotalTags.Add(id);
        return cat;
    }

    public FormulaVersion? Current(int tagId) => Tags.TryGetValue(tagId, out var l) ? l[^1] : null;

    /// <summary>The version that applies to a bucket starting at <paramref name="bucket"/>.</summary>
    public FormulaVersion? At(int tagId, DateTime bucket)
    {
        if (!Tags.TryGetValue(tagId, out var list)) return null;
        for (var i = list.Count - 1; i >= 0; i--)
            if (list[i].ValidFrom is null || list[i].ValidFrom <= bucket) return list[i];
        return null;
    }

    /// <summary>Default field of an input: total when it has one, else the average.</summary>
    public string DefaultField(int tagId) => TotalTags.Contains(tagId) ? "total" : "avg";

    /// <summary>The field a calculated tag's own value is stored in.</summary>
    public string ResultField(int tagId) => Current(tagId)?.Result == "value" ? "avg" : "total";

    /// <summary>Calculated tags read by these ones, through any version, themselves included.</summary>
    public HashSet<int> Closure(IEnumerable<int> tagIds)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<int>(tagIds.Where(IsCalc));
        while (stack.Count > 0)
        {
            var t = stack.Pop();
            if (!seen.Add(t)) continue;
            foreach (var v in Tags[t])
                foreach (var i in v.Inputs)
                    if (IsCalc(i) && !seen.Contains(i)) stack.Push(i);
        }
        return seen;
    }

    /// <summary>Non-calculated inputs of these calculated tags (through other calculated tags too).</summary>
    public HashSet<int> RawInputs(IEnumerable<int> calcTags)
    {
        var set = new HashSet<int>();
        foreach (var t in Closure(calcTags))
            foreach (var v in Tags[t])
                foreach (var i in v.Inputs)
                    if (!IsCalc(i)) set.Add(i);
        return set;
    }

    /// <summary>How deep a calculated tag sits: 0 when it reads only measured tags. Cycles count as very deep.</summary>
    public int Depth(int tagId) => Depth(tagId, []);

    private int Depth(int tagId, HashSet<int> path)
    {
        if (!IsCalc(tagId)) return -1;
        if (!path.Add(tagId)) return 1000;
        var d = 0;
        foreach (var v in Tags[tagId])
            foreach (var i in v.Inputs)
                if (IsCalc(i)) d = Math.Max(d, Depth(i, path) + 1);
        path.Remove(tagId);
        return Math.Min(d, 1000);
    }

    /// <summary>Calculated tags in an order where every tag comes after the tags it reads.</summary>
    public List<int> InOrder(IEnumerable<int> tagIds) => tagIds.Distinct().OrderBy(Depth).ThenBy(t => t).ToList();

    /// <summary>
    /// Works out a calculated tag for one bucket. <paramref name="get"/> returns an input's
    /// (tag id, field) value or null.
    /// </summary>
    public double? Evaluate(int tagId, DateTime bucket, double hours, Func<int, string, double?> get)
    {
        var v = At(tagId, bucket);
        if (v is null) return null;
        return v.Parsed.Evaluate((name, field) =>
        {
            if (!NameToId.TryGetValue(name, out var id)) return null;
            return get(id, field ?? DefaultField(id));
        }, hours);
    }

    /// <summary>A stored rollup row for a calculated value.</summary>
    public RollupRow MakeRow(int tagId, DateTime bucket, DateTime bucketEnd, double value)
    {
        var r = new RollupRow { TagId = tagId, Bucket = bucket, BucketEnd = bucketEnd, Count = 1, GoodSeconds = (bucketEnd - bucket).TotalSeconds };
        if (ResultField(tagId) == "total") r.Total = value;
        else r.Avg = r.Min = r.Max = r.First = r.Last = value;
        r.CalcAvg = r.Avg; r.CalcMin = r.Min; r.CalcMax = r.Max; r.CalcTotal = r.Total;
        return r;
    }

    /// <summary>
    /// Evaluates calculated tags (in dependency order) for each bucket of <paramref name="inputs"/>:
    /// rows of the tags they read, keyed by bucket. Results are added to the inputs as they go, so
    /// a calculated tag can read another one.
    /// </summary>
    public List<RollupRow> EvaluateAll(IEnumerable<int> calcTags, IEnumerable<RollupRow> inputs, Func<RollupRow, bool>? keepExisting = null)
    {
        var byBucket = new SortedDictionary<DateTime, Dictionary<int, RollupRow>>();
        foreach (var r in inputs)
        {
            if (!byBucket.TryGetValue(r.Bucket, out var d)) byBucket[r.Bucket] = d = [];
            d[r.TagId] = r;
        }
        var order = InOrder(calcTags);
        var output = new List<RollupRow>();
        foreach (var (bucket, rows) in byBucket)
        {
            var end = rows.Values.Max(r => r.BucketEnd);
            var hours = (end - bucket).TotalHours;
            foreach (var t in order)
            {
                if (rows.TryGetValue(t, out var existing) && keepExisting?.Invoke(existing) == true) continue;
                var v = Evaluate(t, bucket, hours, (id, f) => rows.TryGetValue(id, out var r) ? r.Get(f) ?? Extra(r, f) : null);
                if (v is not { } value) { rows.Remove(t); continue; }
                var row = MakeRow(t, bucket, end, value);
                row.Partial = rows.Values.Any(r => r.Partial);
                rows[t] = row;
                output.Add(row);
            }
        }
        return output;
    }

    private static double? Extra(RollupRow r, string f) => f switch { "first" => r.First, "last" => r.Last, _ => null };

    /// <summary>
    /// Recalculates and stores the rollups of calculated tags for buckets in [from, to) at one
    /// level, from the reported (corrected) rollups of their inputs.
    /// </summary>
    public async Task<int> RefreshAsync(NpgsqlConnection c, IDbTransaction tx, IReadOnlyCollection<int> calcTags, string level,
        DateTime from, DateTime to, CancellationToken ct)
    {
        if (level is not ("1h" or "1d")) throw new ArgumentException("level");
        var tags = calcTags.Where(IsCalc).ToList();
        if (tags.Count == 0 || to <= from) return 0;
        // Everything they read, measured or calculated (calculated inputs outside this batch come from the database).
        var inputs = tags.SelectMany(t => Tags[t]).SelectMany(v => v.Inputs).Distinct().Where(i => !tags.Contains(i)).ToArray();
        var rows = inputs.Length == 0 ? [] : (await c.QueryAsync<RollupRow>(new CommandDefinition($@"
            SELECT tag_id, bucket, bucket_end, avg, min, max, total, first, last, count, good_seconds
            FROM ostrich.report_{level} WHERE tag_id = ANY(@inputs) AND bucket >= @from AND bucket < @to",
            new { inputs, from, to }, tx, commandTimeout: 600, cancellationToken: ct))).ToList();
        var results = EvaluateAll(tags, rows);
        await c.ExecuteAsync(new CommandDefinition(
            $"DELETE FROM ostrich.calc_{level} WHERE tag_id = ANY(@tags) AND bucket >= @from AND bucket < @to",
            new { tags = tags.ToArray(), from, to }, tx, commandTimeout: 600, cancellationToken: ct));
        if (results.Count == 0) return 0;
        await c.ExecuteAsync(new CommandDefinition($@"
            INSERT INTO ostrich.calc_{level} (tag_id, bucket, bucket_end, avg, min, max, first, last, count, good_count, good_seconds, total)
            SELECT t, b, e, a, a, a, a, a, 1, 1, s, tot
            FROM unnest(@t, @b, @e, @a, @s, @tot) AS x(t, b, e, a, s, tot)",
            new
            {
                t = results.Select(r => r.TagId).ToArray(),
                b = results.Select(r => r.Bucket).ToArray(),
                e = results.Select(r => r.BucketEnd).ToArray(),
                a = results.Select(r => r.Avg).ToArray(),
                s = results.Select(r => r.GoodSeconds).ToArray(),
                tot = results.Select(r => r.Total).ToArray(),
            }, tx, commandTimeout: 600, cancellationToken: ct));
        return results.Count;
    }

    /// <summary>
    /// Combines a calculated tag over a longer period (a month, the year so far). Totals add up
    /// (corrections included); a value is worked out again from the combined inputs, so a ratio
    /// such as kWh per tonne is total kWh / total tonnes, not an average of daily ratios.
    /// </summary>
    public RollupRow? Combine(int tagId, IReadOnlyCollection<RollupRow> ownRows, IEnumerable<RollupRow> inputRows)
    {
        if (ResultField(tagId) == "total" || ownRows.Count == 0) return ownRows.Count == 0 ? null : ReportRepository.Combine(ownRows);
        var from = ownRows.Min(r => r.Bucket);
        var to = ownRows.Max(r => r.BucketEnd);
        // One combined row per raw input, then calculated tags in order on top.
        var combined = inputRows.Where(r => r.Bucket >= from && r.Bucket < to)
            .GroupBy(r => r.TagId)
            .Select(g =>
            {
                var c = ReportRepository.Combine(g);
                c.Bucket = from;
                return c;
            }).ToList();
        if (combined.Count == 0) return ReportRepository.Combine(ownRows);
        var closure = Closure([tagId]);
        var values = EvaluateAll(closure, combined);
        var mine = values.FirstOrDefault(r => r.TagId == tagId);
        if (mine is null) return ReportRepository.Combine(ownRows);
        var own = ReportRepository.Combine(ownRows);
        mine.BucketEnd = to;
        mine.Min = own.Min;
        mine.Max = own.Max;
        mine.First = own.First;
        mine.Last = own.Last;
        mine.GoodSeconds = own.GoodSeconds;
        mine.IsEdited = own.IsEdited;
        mine.Partial = own.Partial;
        mine.EditedFields = own.EditedFields;
        return mine;
    }
}
