using System.Globalization;

namespace Ostrich.Server.Reporting;

/// <summary>
/// A report period in the site's time zone, aligned to the production day: a year to date (rows
/// per month, from daily rollups), a month (rows per day) or a production day (rows per hour).
/// </summary>
public sealed record ReportPeriod(string Kind, DateOnly Anchor, ReportRepository.Site Site)
{
    public static readonly (string Key, string Label)[] Kinds = [("year", "Year to date"), ("month", "Month"), ("day", "Day")];

    /// <summary>Level of the rollups read: hourly for a day, daily otherwise.</summary>
    public string Level => Kind == "day" ? "1h" : "1d";

    public DateTime FromUtc => DayStartUtc(Kind switch
    {
        "year" => new DateOnly(Anchor.Year, 1, 1),
        "month" => new DateOnly(Anchor.Year, Anchor.Month, 1),
        _ => Anchor,
    });

    public DateTime ToUtc
    {
        get
        {
            var end = DayStartUtc(Kind switch
            {
                "year" => new DateOnly(Anchor.Year + 1, 1, 1),
                "month" => new DateOnly(Anchor.Year, Anchor.Month, 1).AddMonths(1),
                _ => Anchor.AddDays(1),
            });
            // Year to date stops now.
            return Kind == "year" && end > DateTime.UtcNow && FromUtc < DateTime.UtcNow ? DateTime.UtcNow : end;
        }
    }

    public DateTime DayStartUtc(DateOnly day) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue) + Site.DayStart, DateTimeKind.Unspecified), Site.Zone);

    public DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Site.Zone);

    /// <summary>The production day a bucket belongs to (its local start, less the day-start offset).</summary>
    public DateOnly ProductionDay(DateTime bucketUtc) => DateOnly.FromDateTime(Local(bucketUtc) - Site.DayStart);

    /// <summary>Key of the row a rollup bucket falls in: the month for a year, the bucket itself otherwise.</summary>
    public DateTime RowKey(DateTime bucketUtc) => Kind == "year"
        ? new DateTime(ProductionDay(bucketUtc).Year, ProductionDay(bucketUtc).Month, 1)
        : bucketUtc;

    public string RowLabel(DateTime key) => Kind switch
    {
        "year" => key.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
        "month" => ProductionDay(key).ToString("ddd d MMM", CultureInfo.InvariantCulture),
        _ => Local(key).ToString("HH:mm", CultureInfo.InvariantCulture) + "–" + Local(key.AddHours(1)).ToString("HH:mm", CultureInfo.InvariantCulture),
    };

    /// <summary>Rows that can be corrected are hours and days (not months).</summary>
    public bool RowsEditable => Kind != "year";

    public string Title => Kind switch
    {
        "year" => $"{Anchor.Year} year to date",
        "month" => Anchor.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
        _ => $"Production day {Anchor:ddd d MMM yyyy}",
    };

    public ReportPeriod Shift(int n) => this with
    {
        Anchor = Kind switch { "year" => Anchor.AddYears(n), "month" => Anchor.AddMonths(n), _ => Anchor.AddDays(n) },
    };

    public static DateOnly Today(ReportRepository.Site site) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, site.Zone) - site.DayStart);
}
