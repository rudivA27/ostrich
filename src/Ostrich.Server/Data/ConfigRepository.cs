using Ostrich.Core.Protocol;
using System.Text;
using System.Text.Json;
using Dapper;

namespace Ostrich.Server.Data;

/// <summary>Reads and changes historian configuration: collectors, sources, signal types, tags, settings.</summary>
public sealed class ConfigRepository(Db db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---- Overview -------------------------------------------------------------------

    public async Task<Overview> GetOverviewAsync()
    {
        await using var c = await db.OpenAsync();
        var pg = await c.ExecuteScalarAsync<string>("SELECT current_setting('server_version')") ?? "";
        var ts = await c.ExecuteScalarAsync<string?>("SELECT extversion FROM pg_extension WHERE extname = 'timescaledb'");
        var dbBytes = await c.ExecuteScalarAsync<long>("SELECT pg_database_size(current_database())");
        var raw = await c.QuerySingleAsync<(long bytes, long rows)>(@"
            SELECT COALESCE((SELECT hypertable_size('ostrich.tag_value')), 0)
                 + COALESCE((SELECT hypertable_size('ostrich.tag_value_text')), 0),
                   COALESCE((SELECT approximate_row_count('ostrich.tag_value')), 0)
                 + COALESCE((SELECT approximate_row_count('ostrich.tag_value_text')), 0)");
        var counts = await c.QuerySingleAsync<(int tags, int enabled, int sources, int collectors, int users)>(@"
            SELECT (SELECT count(*) FROM ostrich.tag)::int,
                   (SELECT count(*) FROM ostrich.tag WHERE enabled)::int,
                   (SELECT count(*) FROM ostrich.source)::int,
                   (SELECT count(*) FROM ostrich.collector)::int,
                   (SELECT count(*) FROM ostrich.app_user)::int");
        var settings = (await GetSettingsAsync()).ToDictionary(s => s.Key, s => s.Value);
        var tier = SettingText(settings, "licence.tier") ?? "Unlimited";
        return new Overview(pg, ts, dbBytes, raw.bytes, raw.rows, counts.tags, counts.enabled, counts.sources, counts.collectors,
            counts.users, tier, Licence.TagLimit(tier), SettingText(settings, "site.name") ?? "Ostrich");
    }

    private static string? SettingText(Dictionary<string, string> s, string key) =>
        s.TryGetValue(key, out var v) ? JsonSerializer.Deserialize<JsonElement>(v) is { ValueKind: JsonValueKind.String } e ? e.GetString() : v : null;

    // ---- Collectors -----------------------------------------------------------------

    public async Task<List<Collector>> GetCollectorsAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<Collector>(@"
            SELECT c.collector_id, c.name, c.host, c.version, c.enabled, c.created_at,
                   c.state AS approval, c.enrolled_at, c.enrolled_from,
                   s.reported_at, s.state, s.values_per_sec, s.buffer_rows, s.buffer_bytes, s.buffer_capacity_bytes,
                   s.last_error, s.details::text AS details_json,
                   (SELECT count(*) FROM ostrich.source x WHERE x.collector_id = c.collector_id)::int AS source_count
            FROM ostrich.collector c LEFT JOIN ostrich.collector_status s USING (collector_id)
            ORDER BY c.name")).ToList();
    }

    public Task SaveCollectorAsync(string actor, Collector x)
    {
        Require(x.Name, "Name");
        return db.ChangeAsync(actor, (c, t) => x.CollectorId == 0
            ? c.ExecuteAsync("INSERT INTO ostrich.collector (name, host, enabled) VALUES (@Name, @Host, @Enabled)", x, t)
            : c.ExecuteAsync("UPDATE ostrich.collector SET name=@Name, host=@Host, enabled=@Enabled WHERE collector_id=@CollectorId", x, t));
    }

    public Task DeleteCollectorAsync(string actor, int id) => db.ChangeAsync(actor, async (c, t) =>
    {
        await c.ExecuteAsync("DELETE FROM ostrich.collector_status WHERE collector_id=@id", new { id }, t);
        await c.ExecuteAsync("DELETE FROM ostrich.collector WHERE collector_id=@id", new { id }, t);
    });

    // ---- Sources --------------------------------------------------------------------

    private sealed record SourceRow(int SourceId, string Name, string Kind, int? CollectorId, string? CollectorName,
        string? Endpoint, bool Enabled, int TagCount, string Settings);

    public async Task<List<Source>> GetSourcesAsync()
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<SourceRow>(@"
            SELECT s.source_id, s.name, s.kind, s.collector_id, c.name AS collector_name, s.endpoint, s.enabled,
                   (SELECT count(*) FROM ostrich.tag t WHERE t.source_id = s.source_id)::int AS tag_count,
                   s.settings::text AS settings
            FROM ostrich.source s LEFT JOIN ostrich.collector c USING (collector_id)
            WHERE s.kind <> 'calc' -- the built-in source of calculated tags is managed on its own page
            ORDER BY s.name");
        return rows.Select(r => new Source
        {
            SourceId = r.SourceId, Name = r.Name, Kind = r.Kind, CollectorId = r.CollectorId, CollectorName = r.CollectorName,
            Endpoint = r.Endpoint, Enabled = r.Enabled, TagCount = r.TagCount,
            OpcUa = JsonSerializer.Deserialize<OpcUaSettings>(r.Settings, Json) ?? new(),
        }).ToList();
    }

    /// <summary>Saves a source. A blank OPC UA password keeps the stored one.</summary>
    public Task SaveSourceAsync(string actor, Source x)
    {
        Require(x.Name, "Name");
        if (x.Kind == "opcua")
        {
            if (string.IsNullOrWhiteSpace(x.Endpoint) || !x.Endpoint.StartsWith("opc.tcp://", StringComparison.OrdinalIgnoreCase))
                throw new ValidationException("Endpoint must be an OPC UA URL such as opc.tcp://wincc01:4862.");
            if ((x.OpcUa.SecurityMode == "None") != (x.OpcUa.SecurityPolicy == "None"))
                throw new ValidationException("Security mode and security policy must both be None, or neither.");
            if (x.OpcUa.Authentication == "Username" && string.IsNullOrWhiteSpace(x.OpcUa.Username))
                throw new ValidationException("Enter the OPC UA user name, or choose anonymous sign-in.");
            if (x.OpcUa.PublishingIntervalMs < 50) throw new ValidationException("Publishing interval must be at least 50 ms.");
        }
        return db.ChangeAsync(actor, async (c, t) =>
        {
            var settings = x.OpcUa;
            if (x.SourceId != 0 && string.IsNullOrEmpty(settings.Password))
            {
                var old = await c.ExecuteScalarAsync<string?>("SELECT settings->>'password' FROM ostrich.source WHERE source_id=@SourceId", x, t);
                settings = Clone(settings);
                settings.Password = old;
            }
            if (settings.Authentication != "Username") { settings = Clone(settings); settings.Username = null; settings.Password = null; }
            var p = new { x.SourceId, x.Name, x.Kind, x.CollectorId, x.Endpoint, x.Enabled, Settings = JsonSerializer.Serialize(settings, Json) };
            if (x.SourceId == 0)
                await c.ExecuteAsync(@"INSERT INTO ostrich.source (name, kind, collector_id, endpoint, settings, enabled)
                                       VALUES (@Name, @Kind, @CollectorId, @Endpoint, @Settings::jsonb, @Enabled)", p, t);
            else
                await c.ExecuteAsync(@"UPDATE ostrich.source SET name=@Name, kind=@Kind, collector_id=@CollectorId, endpoint=@Endpoint,
                                       settings=@Settings::jsonb, enabled=@Enabled WHERE source_id=@SourceId", p, t);
        });
    }

    private static OpcUaSettings Clone(OpcUaSettings s) => JsonSerializer.Deserialize<OpcUaSettings>(JsonSerializer.Serialize(s, Json), Json)!;

    public Task DeleteSourceAsync(string actor, int id) =>
        db.ChangeAsync(actor, (c, t) => c.ExecuteAsync("DELETE FROM ostrich.source WHERE source_id=@id", new { id }, t));

    /// <summary>Trusts an OPC UA server certificate (by thumbprint) for a source; the collector picks it up with its next configuration.</summary>
    public Task TrustCertificateAsync(string actor, int sourceId, string thumbprint, bool trust) => db.ChangeAsync(actor, async (c, t) =>
    {
        var json = await c.ExecuteScalarAsync<string>("SELECT settings::text FROM ostrich.source WHERE source_id=@sourceId FOR UPDATE", new { sourceId }, t)
                   ?? throw new ValidationException("That data source no longer exists.");
        var settings = JsonSerializer.Deserialize<OpcUaSettings>(json, Json) ?? new();
        settings.TrustedCertificates.RemoveAll(x => string.Equals(x, thumbprint, StringComparison.OrdinalIgnoreCase));
        if (trust) settings.TrustedCertificates.Add(thumbprint.ToUpperInvariant());
        await c.ExecuteAsync("UPDATE ostrich.source SET settings=@s::jsonb WHERE source_id=@sourceId",
            new { sourceId, s = JsonSerializer.Serialize(settings, Json) }, t);
    });

    // ---- Signal types (default deadbands) -------------------------------------------

    public async Task<List<SignalType>> GetSignalTypesAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<SignalType>(@"
            SELECT s.*, (SELECT count(*) FROM ostrich.tag t WHERE t.signal_type = s.name)::int AS tag_count
            FROM ostrich.signal_type s ORDER BY s.name")).ToList();
    }

    public Task SaveSignalTypeAsync(string actor, SignalType x, bool isNew)
    {
        Require(x.Name, "Name");
        ValidateFilter(x.ExcDev, x.ExcDevPct, x.CompDev, x.CompDevPct);
        const string cols = "description=@Description, log_mode=@LogMode, exc_dev=@ExcDev, exc_dev_pct=@ExcDevPct, exc_max=@ExcMax, " +
                            "comp_dev=@CompDev, comp_dev_pct=@CompDevPct, comp_min=@CompMin, comp_max=@CompMax, step=@Step";
        return db.ChangeAsync(actor, (c, t) => isNew
            ? c.ExecuteAsync(@"INSERT INTO ostrich.signal_type (name, description, log_mode, exc_dev, exc_dev_pct, exc_max, comp_dev, comp_dev_pct, comp_min, comp_max, step)
                               VALUES (@Name, @Description, @LogMode, @ExcDev, @ExcDevPct, @ExcMax, @CompDev, @CompDevPct, @CompMin, @CompMax, @Step)", x, t)
            : c.ExecuteAsync($"UPDATE ostrich.signal_type SET {cols} WHERE name=@Name", x, t));
    }

    public Task DeleteSignalTypeAsync(string actor, string name) =>
        db.ChangeAsync(actor, (c, t) => c.ExecuteAsync("DELETE FROM ostrich.signal_type WHERE name=@name", new { name }, t));

    // ---- Tags -----------------------------------------------------------------------

    private const string TagSelect = @"
        SELECT t.*, s.name AS source_name, e.log_mode AS eff_log_mode, e.exc_dev AS eff_exc_dev,
               e.comp_dev AS eff_comp_dev, e.comp_max AS eff_comp_max
        FROM ostrich.tag t
        JOIN ostrich.source s USING (source_id)
        JOIN ostrich.tag_effective e USING (tag_id)";

    public async Task<TagPage> GetTagsAsync(TagQuery q)
    {
        var where = new StringBuilder(" WHERE true");
        var p = new DynamicParameters();
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            where.Append(" AND (t.name ILIKE @s OR t.description ILIKE @s OR t.source_addr ILIKE @s)");
            p.Add("s", "%" + q.Search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        }
        if (q.SourceId is { } sid) { where.Append(" AND t.source_id = @sid"); p.Add("sid", sid); }
        if (!string.IsNullOrEmpty(q.SignalType)) { where.Append(" AND t.signal_type = @st"); p.Add("st", q.SignalType); }
        if (!string.IsNullOrEmpty(q.Area)) { where.Append(" AND t.area ILIKE @area"); p.Add("area", q.Area + "%"); }
        if (q.Enabled is { } en) { where.Append(" AND t.enabled = @en"); p.Add("en", en); }
        p.Add("lim", q.PageSize);
        p.Add("off", q.Page * q.PageSize);

        await using var c = await db.OpenAsync();
        var total = await c.ExecuteScalarAsync<int>("SELECT count(*)::int FROM ostrich.tag t" + where, p);
        var items = (await c.QueryAsync<Tag>(TagSelect + where + " ORDER BY t.name LIMIT @lim OFFSET @off", p)).ToList();
        return new TagPage(items, total);
    }

    public async Task<Tag?> GetTagAsync(int id)
    {
        await using var c = await db.OpenAsync();
        return await c.QuerySingleOrDefaultAsync<Tag>(TagSelect + " WHERE t.tag_id = @id", new { id });
    }

    public async Task<List<string>> GetAreasAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<string>("SELECT DISTINCT area FROM ostrich.tag WHERE area IS NOT NULL ORDER BY 1")).ToList();
    }

    internal const string TagColumns = "name, description, data_type, signal_type, unit, span_lo, span_hi, source_id, source_addr, sample_ms, " +
        "log_mode, exc_dev, exc_dev_pct, exc_max, comp_dev, comp_dev_pct, comp_min, comp_max, step, is_counter, rate_period, area, enabled";
    internal const string TagValues = "@Name, @Description, @DataType, @SignalType, @Unit, @SpanLo, @SpanHi, @SourceId, @SourceAddr, @SampleMs, " +
        "@LogMode, @ExcDev, @ExcDevPct, @ExcMax, @CompDev, @CompDevPct, @CompMin, @CompMax, @Step, @IsCounter, @RatePeriod, @Area, @Enabled";

    public static void ValidateTag(Tag x)
    {
        Require(x.Name, "Name");
        Require(x.SourceAddr, "Address");
        if (x.SourceId == 0) throw new ValidationException("Choose a data source.");
        if (!Tag.DataTypes.Contains(x.DataType)) throw new ValidationException($"Data type must be one of {string.Join(", ", Tag.DataTypes)}.");
        if (x.LogMode is not null && !Tag.LogModes.Contains(x.LogMode)) throw new ValidationException($"Logging mode must be one of {string.Join(", ", Tag.LogModes)}.");
        if (x.SampleMs <= 0) throw new ValidationException("Sample interval must be more than 0 ms.");
        if (x.SpanLo is { } lo && x.SpanHi is { } hi && hi <= lo) throw new ValidationException("Span high must be above span low.");
        ValidateFilter(x.ExcDev, x.ExcDevPct, x.CompDev, x.CompDevPct);
    }

    private static void ValidateFilter(double? excDev, double? excPct, double? compDev, double? compPct)
    {
        if (excDev < 0 || excPct < 0 || compDev < 0 || compPct < 0) throw new ValidationException("Deadbands cannot be negative.");
        if (excDev is not null && excPct is not null) throw new ValidationException("Give the exception deviation in units or in % of span, not both.");
        if (compDev is not null && compPct is not null) throw new ValidationException("Give the compression deviation in units or in % of span, not both.");
    }

    public Task<int> SaveTagAsync(string actor, Tag x)
    {
        ValidateTag(x);
        return db.ChangeAsync(actor, async (c, t) =>
        {
            if (x.TagId == 0)
                return await c.ExecuteScalarAsync<int>($"INSERT INTO ostrich.tag ({TagColumns}) VALUES ({TagValues}) RETURNING tag_id", x, t);
            var oldName = await c.ExecuteScalarAsync<string>("SELECT name FROM ostrich.tag WHERE tag_id=@TagId FOR UPDATE", x, t);
            await c.ExecuteAsync($"UPDATE ostrich.tag SET ({TagColumns}) = ({TagValues}) WHERE tag_id=@TagId", x, t);
            // Keep the old name working for queries and reports after a rename.
            if (oldName is not null && oldName != x.Name)
                await c.ExecuteAsync("INSERT INTO ostrich.tag_alias (alias, tag_id) VALUES (@oldName, @TagId) ON CONFLICT (alias) DO UPDATE SET tag_id = EXCLUDED.tag_id",
                    new { oldName, x.TagId }, t);
            return x.TagId;
        });
    }

    /// <summary>
    /// Adds tags found by browsing a source. Tags whose address the source already has are skipped;
    /// a name already in use gets a numeric suffix. All or nothing: one transaction, written in batches
    /// (<paramref name="progress"/> gets the number written so far).
    /// </summary>
    public Task<(int Added, int Skipped)> ImportTagsAsync(string actor, int sourceId, IReadOnlyList<Tag> tags, Action<int>? progress = null)
    {
        foreach (var t in tags) { t.SourceId = sourceId; ValidateTag(t); }
        return db.ChangeAsync(actor, async (c, tx) =>
        {
            var addresses = (await c.QueryAsync<string>("SELECT source_addr FROM ostrich.tag WHERE source_id=@sourceId", new { sourceId }, tx)).ToHashSet();
            var names = (await c.QueryAsync<string>("SELECT name FROM ostrich.tag", transaction: tx)).ToHashSet(StringComparer.Ordinal);
            int added = 0, skipped = 0;
            var toAdd = new List<Tag>(tags.Count);
            foreach (var t in tags)
            {
                if (!addresses.Add(t.SourceAddr)) { skipped++; continue; }
                var name = t.Name;
                for (var i = 2; names.Contains(name); i++) name = $"{t.Name}_{i}";
                names.Add(name);
                t.Name = name;
                toAdd.Add(t);
            }
            var byName = toAdd.ToDictionary(t => t.Name, StringComparer.Ordinal);
            await TagBatch.RunAsync(c, tx, TagBatch.Insert + " RETURNING name, tag_id", toAdd,
                r => { byName[r.GetString(0)].TagId = r.GetInt32(1); added++; }, progress);
            return (added, skipped);
        });
    }

    /// <summary>Tags with history cannot be deleted (raw data is kept forever); they can be disabled.</summary>
    public Task DeleteTagAsync(string actor, int id) => db.ChangeAsync(actor, async (c, t) =>
    {
        var hasData = await c.ExecuteScalarAsync<bool>(@"SELECT EXISTS (SELECT 1 FROM ostrich.tag_value WHERE tag_id=@id)
                                                       OR EXISTS (SELECT 1 FROM ostrich.tag_value_text WHERE tag_id=@id)", new { id }, t);
        if (hasData) throw new ValidationException("This tag has history, which is kept forever. Disable the tag instead.");
        await c.ExecuteAsync("DELETE FROM ostrich.tag_alias WHERE tag_id=@id", new { id }, t);
        await c.ExecuteAsync("DELETE FROM ostrich.tag WHERE tag_id=@id", new { id }, t);
    });

    public Task SetTagsEnabledAsync(string actor, IReadOnlyCollection<int> ids, bool enabled) =>
        db.ChangeAsync(actor, (c, t) => c.ExecuteAsync("UPDATE ostrich.tag SET enabled=@enabled WHERE tag_id = ANY(@ids) AND enabled <> @enabled",
            new { ids = ids.ToArray(), enabled }, t));

    // ---- Settings and audit ---------------------------------------------------------

    public async Task<List<Setting>> GetSettingsAsync()
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<Setting>("SELECT key, value::text AS value, description, updated_at FROM ostrich.instance_setting ORDER BY key")).ToList();
    }

    public Task SaveSettingAsync(string actor, string key, string jsonValue)
    {
        try { JsonDocument.Parse(jsonValue).Dispose(); }
        catch (JsonException) { throw new ValidationException($"{key}: not a valid value."); }
        return db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
            "UPDATE ostrich.instance_setting SET value=@v::jsonb WHERE key=@key AND value <> @v::jsonb", new { key, v = jsonValue }, t));
    }

    public async Task<List<AuditEntry>> GetAuditAsync(string? entity, string? search, int limit = 500)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<AuditEntry>(@"
            SELECT audit_id, at, actor, action, entity, entity_key, old_value::text AS old_value, new_value::text AS new_value
            FROM ostrich.audit_log
            WHERE (@entity::text IS NULL OR entity = @entity)
              AND (@search::text IS NULL OR actor ILIKE @search OR entity_key ILIKE @search)
            ORDER BY audit_id DESC LIMIT @limit",
            new { entity = string.IsNullOrEmpty(entity) ? null : entity, search = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%", limit })).ToList();
    }

    internal static void Require(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ValidationException($"{field} is required.");
    }
}
