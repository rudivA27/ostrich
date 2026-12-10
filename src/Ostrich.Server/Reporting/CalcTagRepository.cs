using Dapper;
using Npgsql;
using Ostrich.Server.Data;

namespace Ostrich.Server.Reporting;

public sealed class CalcTagInfo
{
    public int TagId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Unit { get; set; }
    public string? Area { get; set; }
    public int Version { get; set; }
    public string Formula { get; set; } = "";
    public string Result { get; set; } = "total";
    public DateTime? ValidFrom { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed record FormulaCheck(Formula Formula, int[] Inputs, IReadOnlyList<string> Inputnames);

public sealed record PreviewRow(DateTime Bucket, double? Value);

/// <summary>Calculated tags: create them, add formula versions, check and preview formulas.</summary>
public sealed class CalcTagRepository(Db db, ReportRepository reports)
{
    public async Task<List<CalcTagInfo>> GetAllAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<CalcTagInfo>(@"
            SELECT t.tag_id, t.name, t.description, t.unit, t.area, f.version, f.formula, f.result, f.valid_from, f.created_by, f.created_at
            FROM ostrich.tag t
            JOIN LATERAL (SELECT * FROM ostrich.tag_formula f WHERE f.tag_id = t.tag_id ORDER BY version DESC LIMIT 1) f ON true
            ORDER BY t.name")).ToList();
    }

    public async Task<List<FormulaVersion>> GetVersionsAsync(int tagId)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<FormulaVersion>(
            "SELECT formula_id, tag_id, version, formula, result, inputs, valid_from, reason, created_by, created_at FROM ostrich.tag_formula WHERE tag_id = @tagId ORDER BY version DESC",
            new { tagId })).ToList();
    }

    /// <summary>Parses a formula and checks its tags exist, are numeric and do not read the tag itself.</summary>
    public async Task<FormulaCheck> CheckAsync(string text, int? selfTagId)
    {
        Formula f;
        try { f = Formula.Parse(text); }
        catch (FormatException ex) { throw new ValidationException(ex.Message); }
        if (f.TagNames.Count == 0) throw new ValidationException("The formula uses no tags. Put tag names in square brackets, e.g. [Line1.Tonnes].");
        await using var c = await db.OpenAsync();
        var found = (await c.QueryAsync<(string Name, int TagId, string DataType)>(@"
            SELECT n.name, t.tag_id, t.data_type
            FROM unnest(@names) n(name)
            JOIN LATERAL (SELECT tag_id FROM ostrich.tag WHERE lower(name) = lower(n.name)
                          UNION ALL SELECT tag_id FROM ostrich.tag_alias WHERE lower(alias) = lower(n.name) LIMIT 1) x ON true
            JOIN ostrich.tag t ON t.tag_id = x.tag_id", new { names = f.TagNames.ToArray() })).ToList();
        var missing = f.TagNames.Where(n => !found.Any(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (missing.Count > 0) throw new ValidationException($"Unknown tag(s): {string.Join(", ", missing.Select(m => $"[{m}]"))}.");
        var text_ = found.Where(x => x.DataType == "string").Select(x => x.Name).ToList();
        if (text_.Count > 0) throw new ValidationException($"Text tags have no rollups: {string.Join(", ", text_)}.");
        var inputs = found.Select(x => x.TagId).Distinct().ToArray();
        if (selfTagId is { } self)
        {
            if (inputs.Contains(self)) throw new ValidationException("A calculated tag cannot read itself.");
            var cat = await CalcCatalog.LoadAsync(c);
            if (cat.Closure(inputs).Contains(self)) throw new ValidationException("This would make a loop: a tag in the formula already reads this tag.");
        }
        return new FormulaCheck(f, inputs, f.TagNames);
    }

    public async Task<int> CreateAsync(string actor, string name, string? description, string? unit, string? area,
        string formula, string result, string reason)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new ValidationException("Enter a name for the calculated tag.");
        if (name.Length > 200 || name.IndexOfAny(['[', ']']) >= 0) throw new ValidationException("Tag names cannot contain [ or ] (and at most 200 characters).");
        CheckResult(result);
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) reason = "Created";
        var check = await CheckAsync(formula, null);
        try
        {
            return await db.ChangeAsync(actor, async (c, t) =>
            {
                var tagId = await c.ExecuteScalarAsync<int>(@"
                    INSERT INTO ostrich.tag (name, description, data_type, signal_type, unit, source_id, source_addr, area, log_mode)
                    SELECT @name, @description, 'double', 'analog', @unit, source_id, 'formula', @area, 'all'
                    FROM ostrich.source WHERE kind = 'calc' ORDER BY source_id LIMIT 1
                    RETURNING tag_id", new { name, description = Blank(description), unit = Blank(unit), area = Blank(area) }, t);
                await InsertVersionAsync(c, t, actor, tagId, 1, check, result, null, reason);
                return tagId;
            });
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ValidationException($"There is already a tag called '{name}'.");
        }
    }

    public async Task AddVersionAsync(string actor, int tagId, string formula, string result, DateTime? validFrom, string reason)
    {
        CheckResult(result);
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new ValidationException("Give a reason for the change (at least 3 characters); it is kept in the history.");
        var check = await CheckAsync(formula, tagId);
        await db.ChangeAsync(actor, async (c, t) =>
        {
            var version = await c.ExecuteScalarAsync<int?>("SELECT max(version) FROM ostrich.tag_formula WHERE tag_id = @tagId", new { tagId }, t)
                          ?? throw new ValidationException("This is not a calculated tag.");
            await InsertVersionAsync(c, t, actor, tagId, version + 1, check, result, validFrom, reason);
        });
    }

    public Task UpdateDetailsAsync(string actor, int tagId, string? description, string? unit, string? area) =>
        db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
            "UPDATE ostrich.tag SET description = @description, unit = @unit, area = @area, updated_at = now() WHERE tag_id = @tagId AND ostrich.is_calc_tag(tag_id)",
            new { tagId, description = Blank(description), unit = Blank(unit), area = Blank(area) }, t));

    /// <summary>Works the formula out for recent buckets without saving anything.</summary>
    public async Task<List<PreviewRow>> PreviewAsync(string formula, string result, string level, DateTime from, DateTime to, int? selfTagId)
    {
        var check = await CheckAsync(formula, selfTagId);
        CalcCatalog cat;
        await using (var c = await db.OpenAsync()) cat = await CalcCatalog.LoadAsync(c, always: true);
        const int previewId = -1;
        cat.Tags[previewId] = [new FormulaVersion { TagId = previewId, Version = 1, Formula = formula, Result = result, Inputs = check.Inputs }];
        var rows = await reports.GetRowsAsync(cat.RawInputs([previewId]), level, from, to);
        var values = cat.EvaluateAll(cat.Closure([previewId]), rows).Where(r => r.TagId == previewId)
            .ToDictionary(r => r.Bucket, r => r.Get(result == "total" ? "total" : "avg"));
        var buckets = rows.Select(r => r.Bucket).Distinct().Order();
        return buckets.Select(b => new PreviewRow(b, values.GetValueOrDefault(b))).ToList();
    }

    private static Task InsertVersionAsync(NpgsqlConnection c, System.Data.IDbTransaction t, string actor, int tagId, int version,
        FormulaCheck check, string result, DateTime? validFrom, string reason) =>
        c.ExecuteAsync(@"
            INSERT INTO ostrich.tag_formula (tag_id, version, formula, result, inputs, valid_from, reason, created_by)
            VALUES (@tagId, @version, @formula, @result, @inputs, @validFrom, @reason, @actor)",
            new { tagId, version, formula = check.Formula.Text, result, inputs = check.Inputs, validFrom, reason = reason.Trim(), actor }, t);

    private static void CheckResult(string result)
    {
        if (result is not ("total" or "value")) throw new ValidationException("Choose whether the result is a total or a value.");
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
