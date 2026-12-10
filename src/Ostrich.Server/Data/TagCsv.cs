using System.Globalization;
using System.Text;
using Dapper;

namespace Ostrich.Server.Data;

public sealed record CsvImportResult(int Inserted, int Updated, IReadOnlyList<string> Errors)
{
    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// Bulk tag configuration as CSV (comma separated, header row, UTF-8). Import
/// inserts new tag names and updates existing ones, all or nothing.
/// </summary>
public sealed class TagCsv(Db db)
{
    public static readonly string[] Columns =
    [
        "name", "description", "source", "address", "data_type", "signal_type", "unit", "span_lo", "span_hi", "sample_ms",
        "log_mode", "exc_dev", "exc_dev_pct", "exc_max", "comp_dev", "comp_dev_pct", "comp_min", "comp_max", "step",
        "is_counter", "area", "enabled", "rate_period",
    ];

    private static readonly HashSet<string> Required = ["name", "source", "address"];

    public async Task<string> ExportAsync()
    {
        await using var c = await db.OpenAsync();
        var tags = await c.QueryAsync<Tag>("SELECT t.*, s.name AS source_name FROM ostrich.tag t JOIN ostrich.source s USING (source_id) ORDER BY t.name");
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(',', Columns));
        foreach (var t in tags)
        {
            string?[] v =
            [
                t.Name, t.Description, t.SourceName, t.SourceAddr, t.DataType, t.SignalType, t.Unit, Num(t.SpanLo), Num(t.SpanHi),
                t.SampleMs.ToString(CultureInfo.InvariantCulture), t.LogMode, Num(t.ExcDev), Num(t.ExcDevPct), Duration.Format(t.ExcMax),
                Num(t.CompDev), Num(t.CompDevPct), Duration.Format(t.CompMin), Duration.Format(t.CompMax), Bool(t.Step),
                Bool(t.IsCounter), t.Area, Bool(t.Enabled), Duration.Format(t.RatePeriod),
            ];
            sb.AppendLine(string.Join(',', v.Select(Quote)));
        }
        return sb.ToString();
    }

    public static string Template() =>
        string.Join(',', Columns) + "\n" +
        "Line1.FT101.PV,Feed flow,WinCC,ns=2;s=Line1.FT101.PV,double,process,m3/h,0,250,1000,,,,,,,,,,false,Plant1/Line1,true,\n" +
        "Line1.P101.Running,Feed pump running,WinCC,ns=2;s=Line1.P101.Running,bool,digital,,,,1000,,,,,,,,,,false,Plant1/Line1,true,\n";

    public async Task<CsvImportResult> ImportAsync(string actor, TextReader reader, CancellationToken ct = default)
    {
        var rows = Parse(reader);
        var errors = new List<string>();
        if (rows.Count == 0) return new(0, 0, ["The file is empty."]);

        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToArray();
        var unknown = header.Where(h => !Columns.Contains(h)).ToList();
        if (unknown.Count > 0) errors.Add($"Unknown column(s): {string.Join(", ", unknown)}. Expected: {string.Join(", ", Columns)}.");
        var missing = Required.Where(r => !header.Contains(r)).ToList();
        if (missing.Count > 0) errors.Add($"Missing required column(s): {string.Join(", ", missing)}.");
        if (errors.Count > 0) return new(0, 0, errors);

        await using (var c = await db.OpenAsync(ct))
        {
            var sources = (await c.QueryAsync<(int id, string name)>("SELECT source_id, name FROM ostrich.source"))
                .ToDictionary(s => s.name, s => s.id, StringComparer.OrdinalIgnoreCase);
            var signalTypes = (await c.QueryAsync<string>("SELECT name FROM ostrich.signal_type")).ToHashSet();
            var tags = new List<Tag>(rows.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 1; i < rows.Count; i++)
            {
                var line = i + 1;
                var r = rows[i];
                if (r.All(string.IsNullOrWhiteSpace)) continue;
                string? Get(string col) { var k = Array.IndexOf(header, col); return k >= 0 && k < r.Length && !string.IsNullOrWhiteSpace(r[k]) ? r[k].Trim() : null; }
                try
                {
                    var t = new Tag
                    {
                        Name = Get("name") ?? "",
                        Description = Get("description"),
                        SourceAddr = Get("address") ?? "",
                        DataType = Get("data_type")?.ToLowerInvariant() ?? "double",
                        SignalType = Get("signal_type") ?? "analog",
                        Unit = Get("unit"),
                        SpanLo = ParseNum(Get("span_lo"), "span_lo"),
                        SpanHi = ParseNum(Get("span_hi"), "span_hi"),
                        SampleMs = (int)(ParseNum(Get("sample_ms"), "sample_ms") ?? 1000),
                        LogMode = Get("log_mode")?.ToLowerInvariant(),
                        ExcDev = ParseNum(Get("exc_dev"), "exc_dev"),
                        ExcDevPct = ParseNum(Get("exc_dev_pct"), "exc_dev_pct"),
                        ExcMax = Duration.Parse(Get("exc_max"), "exc_max"),
                        CompDev = ParseNum(Get("comp_dev"), "comp_dev"),
                        CompDevPct = ParseNum(Get("comp_dev_pct"), "comp_dev_pct"),
                        CompMin = Duration.Parse(Get("comp_min"), "comp_min"),
                        CompMax = Duration.Parse(Get("comp_max"), "comp_max"),
                        Step = ParseBool(Get("step"), "step"),
                        IsCounter = ParseBool(Get("is_counter"), "is_counter") ?? false,
                        Area = Get("area"),
                        Enabled = ParseBool(Get("enabled"), "enabled") ?? true,
                        RatePeriod = Duration.Parse(Get("rate_period"), "rate_period"),
                    };
                    var src = Get("source");
                    if (src is null || !sources.TryGetValue(src, out var sid)) throw new ValidationException($"source '{src}' does not exist. Add it under Data sources first.");
                    t.SourceId = sid;
                    if (!signalTypes.Contains(t.SignalType)) throw new ValidationException($"signal_type '{t.SignalType}' does not exist.");
                    ConfigRepository.ValidateTag(t);
                    if (!seen.Add(t.Name)) throw new ValidationException($"tag '{t.Name}' appears more than once.");
                    tags.Add(t);
                }
                catch (ValidationException ex)
                {
                    errors.Add($"Line {line}: {ex.Message}");
                    if (errors.Count >= 50) { errors.Add("Stopped after 50 errors."); break; }
                }
            }
            if (errors.Count > 0) return new(0, 0, errors);
            if (tags.Count == 0) return new(0, 0, ["The file has no tag rows."]);

            return await db.ChangeAsync(actor, async (conn, tx) =>
            {
                int inserted = 0, updated = 0;
                var cols = ConfigRepository.TagColumns.Split(", ");
                var sql = $@"INSERT INTO ostrich.tag ({ConfigRepository.TagColumns}) VALUES ({ConfigRepository.TagValues})
                    ON CONFLICT (name) DO UPDATE SET ({ConfigRepository.TagColumns}) = ROW({string.Join(", ", cols.Select(col => "EXCLUDED." + col))})
                    WHERE ({string.Join(", ", cols.Select(col => "tag." + col))}) IS DISTINCT FROM ({string.Join(", ", cols.Select(col => "EXCLUDED." + col))})
                    RETURNING (xmax = 0)";
                foreach (var t in tags)
                {
                    ct.ThrowIfCancellationRequested();
                    // Null when the row exists and nothing changed.
                    var isInsert = await conn.ExecuteScalarAsync<bool?>(sql, t, tx);
                    if (isInsert == true) inserted++; else if (isInsert == false) updated++;
                }
                return new CsvImportResult(inserted, updated, []);
            }, ct);
        }
    }

    private static double? ParseNum(string? s, string field) =>
        s is null ? null : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d
            : throw new ValidationException($"{field} '{s}' is not a number (use a dot as decimal separator).");

    private static bool? ParseBool(string? s, string field) => s?.ToLowerInvariant() switch
    {
        null => null,
        "true" or "yes" or "y" or "1" => true,
        "false" or "no" or "n" or "0" => false,
        _ => throw new ValidationException($"{field} '{s}' must be true or false."),
    };

    private static string? Num(double? d) => d?.ToString("R", CultureInfo.InvariantCulture);
    private static string? Bool(bool? b) => b is null ? null : b.Value ? "true" : "false";

    private static string Quote(string? s) =>
        s is null ? "" : s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    /// <summary>RFC 4180 CSV: quoted fields, doubled quotes, newlines inside quotes. Also accepts semicolons if the header uses them.</summary>
    public static List<string[]> Parse(TextReader reader)
    {
        var text = reader.ReadToEnd();
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var firstLine = text.Split('\n', 2)[0];
        var sep = firstLine.Count(ch => ch == ';') > firstLine.Count(ch => ch == ',') ? ';' : ',';
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == sep) { row.Add(field.ToString()); field.Clear(); }
            else if (ch == '\r') { }
            else if (ch == '\n') { row.Add(field.ToString()); field.Clear(); rows.Add([.. row]); row.Clear(); }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add([.. row]); }
        return rows;
    }
}
