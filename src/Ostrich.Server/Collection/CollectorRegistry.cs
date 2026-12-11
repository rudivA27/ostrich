using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Ostrich.Core;
using Ostrich.Core.Filtering;
using Ostrich.Core.Protocol;
using Ostrich.Server.Data;

namespace Ostrich.Server.Collection;

/// <summary>Collector enrolment, authentication, configuration and status (the server side of the collector API).</summary>
public sealed class CollectorRegistry(Db db, ILogger<CollectorRegistry> logger)
{
    private readonly ConcurrentDictionary<int, (byte[] Hash, string State, DateTime Expires)> _auth = new();

    public enum AuthResult { Ok, Unknown, NotApproved }

    /// <summary>Checks a collector's "id.key" credentials. Results are cached for a few seconds.</summary>
    public async Task<(AuthResult Result, int CollectorId, string? State)> AuthenticateAsync(string? credentials)
    {
        if (credentials is null) return (AuthResult.Unknown, 0, null);
        var dot = credentials.IndexOf('.');
        if (dot <= 0 || !int.TryParse(credentials.AsSpan(0, dot), out var id)) return (AuthResult.Unknown, 0, null);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(credentials[(dot + 1)..]));

        if (!_auth.TryGetValue(id, out var entry) || entry.Expires < DateTime.UtcNow)
        {
            await using var c = await db.OpenAsync();
            var row = await c.QuerySingleOrDefaultAsync<(byte[]? KeyHash, string State)>(
                "SELECT key_hash, state FROM ostrich.collector WHERE collector_id = @id", new { id });
            if (row.KeyHash is null) { _auth.TryRemove(id, out _); return (AuthResult.Unknown, id, null); }
            entry = (row.KeyHash, row.State, DateTime.UtcNow.AddSeconds(10));
            _auth[id] = entry;
        }
        if (!CryptographicOperations.FixedTimeEquals(hash, entry.Hash)) return (AuthResult.Unknown, id, null);
        return entry.State == "approved" ? (AuthResult.Ok, id, entry.State) : (AuthResult.NotApproved, id, entry.State);
    }

    public void Forget(int collectorId) => _auth.TryRemove(collectorId, out _);

    /// <summary>
    /// Registers a collector that asks to join. It takes over a collector of the same name that has
    /// no key yet (created in the web interface), else a new one is created. Either way it waits
    /// for an engineer's approval.
    /// </summary>
    public async Task<EnrolResponse> EnrolAsync(EnrolRequest req, string? remoteAddress)
    {
        var name = (req.Name ?? "").Trim();
        if (name.Length is 0 or > 64) throw new ValidationException("Collector name must be 1 to 64 characters.");
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var host = string.IsNullOrWhiteSpace(req.Host) ? null : req.Host.Trim();

        var id = await db.ChangeAsync($"collector:{name}", async (c, t) =>
        {
            var existing = await c.QuerySingleOrDefaultAsync<(int Id, string State)?>(
                "SELECT collector_id, state FROM ostrich.collector WHERE lower(name) = lower(@name) FOR UPDATE", new { name }, t);
            if (existing is { State: "approved" or "pending" })
                throw new EnrolConflictException(
                    $"A collector named '{name}' is already enrolled. To replace it, choose 'Reset key' for it on the Collectors page, or give this collector another name in collector.json.");
            if (existing is { } e)
            {
                await c.ExecuteAsync(@"UPDATE ostrich.collector SET state = 'pending', key_hash = @hash, enrolled_at = now(),
                                       enrolled_from = @remoteAddress, host = COALESCE(@host, host), version = @Version
                                       WHERE collector_id = @Id", new { hash, remoteAddress, host, req.Version, e.Id }, t);
                return e.Id;
            }
            return await c.ExecuteScalarAsync<int>(@"INSERT INTO ostrich.collector (name, host, version, state, key_hash, enrolled_at, enrolled_from)
                VALUES (@name, @host, @Version, 'pending', @hash, now(), @remoteAddress) RETURNING collector_id",
                new { name, host, req.Version, hash, remoteAddress }, t);
        });
        Forget(id);
        logger.LogInformation("Collector {Name} ({Host}, {Address}) enrolled as {Id}; waiting for approval", name, host, remoteAddress, id);
        return new EnrolResponse(id, key, "pending",
            $"Enrolled. An engineer must approve collector '{name}' on the Collectors page of the Ostrich web interface.");
    }

    public Task SetStateAsync(string actor, int collectorId, string state)
    {
        if (state is not ("approved" or "rejected")) throw new ArgumentException("state");
        Forget(collectorId);
        return db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
            "UPDATE ostrich.collector SET state = @state WHERE collector_id = @collectorId AND key_hash IS NOT NULL", new { collectorId, state }, t));
    }

    /// <summary>Forgets the collector's key so a (re)installed collector can enrol under this name again.</summary>
    public Task ResetKeyAsync(string actor, int collectorId)
    {
        Forget(collectorId);
        return db.ChangeAsync(actor, (c, t) => c.ExecuteAsync(
            "UPDATE ostrich.collector SET state = 'waiting', key_hash = NULL WHERE collector_id = @collectorId", new { collectorId }, t));
    }

    public async Task<long> RevisionAsync()
    {
        await using var c = await db.OpenAsync();
        return await c.ExecuteScalarAsync<long>("SELECT revision FROM ostrich.config_state");
    }

    private sealed record SourceRow(int SourceId, string Name, string Kind, string? Endpoint, bool Enabled, string Settings);

    private sealed record TagRow(int TagId, int SourceId, string Name, string DataType, string SourceAddr, int SampleMs, string LogMode,
        double? ExcDev, TimeSpan? ExcMax, double? CompDev, TimeSpan? CompMin, TimeSpan? CompMax, bool? Step);

    /// <summary>The collector's sources and enabled tags with their effective logging settings.</summary>
    public async Task<CollectorConfig> BuildConfigAsync(int collectorId)
    {
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        var revision = await c.ExecuteScalarAsync<long>("SELECT revision FROM ostrich.config_state", transaction: tx);
        var col = await c.QuerySingleAsync<(string Name, bool Enabled)>(
            "SELECT name, enabled FROM ostrich.collector WHERE collector_id = @collectorId", new { collectorId }, tx);
        var sources = (await c.QueryAsync<SourceRow>(@"
            SELECT source_id, name, kind, endpoint, enabled, settings::text AS settings
            FROM ostrich.source WHERE collector_id = @collectorId ORDER BY source_id", new { collectorId }, tx)).ToList();
        var tags = (await c.QueryAsync<TagRow>(@"
            SELECT e.tag_id, e.source_id, e.name, e.data_type, e.source_addr, e.sample_ms, e.log_mode,
                   e.exc_dev, e.exc_max, e.comp_dev, e.comp_min, e.comp_max, e.step
            FROM ostrich.tag_effective e
            JOIN ostrich.source s USING (source_id)
            WHERE s.collector_id = @collectorId AND e.enabled
            ORDER BY e.tag_id", new { collectorId }, tx)).ToList();
        await tx.CommitAsync();

        var bySource = tags.ToLookup(t => t.SourceId);
        return new CollectorConfig
        {
            Revision = revision,
            CollectorId = collectorId,
            Name = col.Name,
            Enabled = col.Enabled,
            Sources = sources.Select(s => new SourceConfig
            {
                SourceId = s.SourceId,
                Name = s.Name,
                Kind = s.Kind,
                Endpoint = s.Endpoint ?? "",
                Enabled = s.Enabled,
                OpcUa = JsonSerializer.Deserialize<OpcUaSettings>(s.Settings, CollectorApi.Json) ?? new(),
                Tags = bySource[s.SourceId].Select(t =>
                {
                    var type = TagDataTypes.Parse(t.DataType);
                    return new TagConfig
                    {
                        TagId = t.TagId,
                        Name = t.Name,
                        Address = t.SourceAddr,
                        DataType = type,
                        SampleMs = t.SampleMs,
                        Filter = new FilterSettings
                        {
                            Mode = FilterSettings.ParseMode(t.LogMode),
                            DataType = type,
                            ExcDev = t.ExcDev ?? 0,
                            ExcMax = t.ExcMax,
                            CompDev = t.CompDev ?? 0,
                            CompMin = t.CompMin ?? TimeSpan.Zero,
                            CompMax = t.CompMax,
                            Step = t.Step ?? false,
                        },
                    };
                }).ToList(),
            }).ToList(),
        };
    }

    public async Task SaveStatusAsync(int collectorId, CollectorStatusReport r)
    {
        var details = JsonSerializer.Serialize(new
        {
            r.Version, r.Host, r.ConfigRevision, r.StoredPerSec, r.Sources,
            r.BufferFiles, r.BufferOldest, r.LastUpload, r.LastErrorAt, r.UploadFailures, r.DroppedValues, r.StartedAt,
        }, CollectorApi.Json);
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(@"
            INSERT INTO ostrich.collector_status (collector_id, reported_at, state, values_per_sec, buffer_rows, buffer_bytes,
                                                  buffer_capacity_bytes, last_error, details)
            VALUES (@collectorId, now(), @State, @ValuesPerSec, @BufferRows, @BufferBytes, @BufferCapacityBytes, @LastError, @details::jsonb)
            ON CONFLICT (collector_id) DO UPDATE SET reported_at = now(), state = EXCLUDED.state, values_per_sec = EXCLUDED.values_per_sec,
              buffer_rows = EXCLUDED.buffer_rows, buffer_bytes = EXCLUDED.buffer_bytes, buffer_capacity_bytes = EXCLUDED.buffer_capacity_bytes,
              last_error = EXCLUDED.last_error, details = EXCLUDED.details",
            new { collectorId, r.State, r.ValuesPerSec, r.BufferRows, r.BufferBytes, r.BufferCapacityBytes, r.LastError, details });
    }
}

public sealed class EnrolConflictException(string message) : Exception(message);
