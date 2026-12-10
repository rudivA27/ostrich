using Dapper;
using Npgsql;

namespace Ostrich.Server.Reporting;

/// <summary>First start of a new site: take the report time zone from Windows.</summary>
public static class SiteDefaults
{
    public static async Task ApplyAsync(NpgsqlDataSource dataSource, ILogger logger)
    {
        try
        {
            var local = TimeZoneInfo.Local;
            var iana = local.HasIanaId ? local.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var id) ? id : null;
            if (iana is null or "UTC" or "Etc/UTC") return;
            await using var c = await dataSource.OpenConnectionAsync();
            await using var tx = await c.BeginTransactionAsync();
            await c.ExecuteAsync("SELECT set_config('ostrich.actor', 'Ostrich setup', true)", transaction: tx);
            // Only while nobody has ever set it (no audit entry for it yet).
            var n = await c.ExecuteAsync(@"
                UPDATE ostrich.instance_setting SET value = to_jsonb(@iana::text)
                WHERE key = 'site.time_zone' AND value = '""UTC""'
                  AND NOT EXISTS (SELECT 1 FROM ostrich.audit_log WHERE entity = 'instance_setting' AND entity_key = 'site.time_zone')",
                new { iana }, tx);
            await tx.CommitAsync();
            if (n > 0) logger.LogInformation("Report time zone set to {Zone} (this computer's time zone)", iana);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not set the default time zone");
        }
    }
}
