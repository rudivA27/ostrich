using System.Globalization;
using System.Text;
using Ostrich.Server.Auth;

namespace Ostrich.Server.Reporting;

/// <summary>CSV downloads of reports and of the rollup correction history (for Excel and auditors).</summary>
public static class ReportExports
{
    public static void MapReportExports(this WebApplication app)
    {
        var viewer = new Microsoft.AspNetCore.Authorization.AuthorizeAttribute { Roles = Roles.Viewer };

        app.MapGet("/export/report.csv", async (string tags, string? period, string? date, ReportRepository reports) =>
        {
            var site = await reports.GetSiteAsync();
            var anchor = DateOnly.TryParse(date, CultureInfo.InvariantCulture, out var d) ? d : ReportPeriod.Today(site);
            var p = new ReportPeriod(period is "month" or "day" ? period : "year", anchor, site);
            var ids = tags.Split(',').Select(s => int.TryParse(s, out var i) ? i : 0).Where(i => i > 0).Distinct().Take(200).ToList();
            var refs = (await reports.GetTagRefsAsync(ids)).ToDictionary(t => t.TagId);
            // Exports always list days (or hours for a day), so they can be summed in Excel.
            var rows = await reports.GetRowsAsync(ids, p.Level, p.FromUtc, p.ToUtc);
            var sb = new StringBuilder();
            sb.AppendLine("tag,unit,start_local,end_local,total,average,minimum,maximum,first,last,good_seconds,corrected,corrected_fields,calculated_total,calculated_average,still_running");
            foreach (var r in rows.OrderBy(r => refs.TryGetValue(r.TagId, out var t) ? t.Name : "").ThenBy(r => r.Bucket))
            {
                if (!refs.TryGetValue(r.TagId, out var t)) continue;
                sb.AppendLine(string.Join(',',
                    Q(t.Name), Q(t.Unit), p.Local(r.Bucket).ToString("yyyy-MM-dd HH:mm"), p.Local(r.BucketEnd).ToString("yyyy-MM-dd HH:mm"),
                    N(r.Total), N(r.Avg), N(r.Min), N(r.Max), N(r.First), N(r.Last), N(r.GoodSeconds),
                    r.IsEdited ? "yes" : "no", Q(string.Join(' ', r.EditedFields ?? [])), N(r.CalcTotal), N(r.CalcAvg), r.Partial ? "yes" : "no"));
            }
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv",
                $"ostrich-report-{p.Kind}-{anchor:yyyyMMdd}.csv");
        }).RequireAuthorization(viewer);

        app.MapGet("/export/edits.csv", async (string? search, ReportRepository reports) =>
        {
            var site = await reports.GetSiteAsync();
            var edits = await reports.GetRecentEditsAsync(search, null, null, 1_000_000);
            var sb = new StringBuilder();
            sb.AppendLine("edit_id,tag,unit,level,bucket_start_local,field,kind,new_value,previous_value,calculated_value,reason,edited_by,edited_at_local");
            foreach (var e in edits)
            {
                sb.AppendLine(string.Join(',', e.EditId.ToString(CultureInfo.InvariantCulture), Q(e.Tag), Q(e.Unit), e.Level,
                    Local(e.Bucket, site).ToString("yyyy-MM-dd HH:mm"), e.Field, e.Kind, N(e.Value), N(e.PrevValue), N(e.CalcValue),
                    Q(e.Reason), Q(e.EditedBy), Local(e.EditedAt, site).ToString("yyyy-MM-dd HH:mm:ss")));
            }
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv",
                $"ostrich-rollup-corrections-{DateTime.Now:yyyyMMdd}.csv");
        }).RequireAuthorization(viewer);
    }

    private static DateTime Local(DateTime utc, ReportRepository.Site site) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), site.Zone);

    private static string N(double? v) => v is { } d && !double.IsNaN(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "";

    private static string Q(string? s) => s is null ? "" : s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
