using System.Globalization;

namespace Ostrich.LoadGen;

public sealed record Options
{
    public string Connection { get; init; } = Environment.GetEnvironmentVariable("OSTRICH_DB") ?? "";
    public int Tags { get; init; } = 40_000;
    public double AnalogShare { get; init; } = 0.75;
    public double CounterShare { get; init; } = 0.05;
    /// <summary>Fraction of analogue/counter samples stored each second. 1.0 = no filtering (worst case); 0.1 emulates the default filters.</summary>
    public double StoreRatio { get; init; } = 1.0;
    public TimeSpan Duration { get; init; } = TimeSpan.FromHours(72);
    public int Writers { get; init; } = 4;
    public int BatchSize { get; init; } = 10_000;
    public TimeSpan ReportEvery { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ProbeEvery { get; init; } = TimeSpan.FromSeconds(60);
    public string OutputDir { get; init; } = Path.Combine(Environment.CurrentDirectory, "loadtest-results");
    public double MaxLagSeconds { get; init; } = 30;
    public bool SetupOnly { get; init; }

    public int AnalogTags => (int)Math.Round(Tags * AnalogShare);
    public int CounterTags => (int)Math.Round(Tags * CounterShare);
    public int DigitalTags => Tags - AnalogTags - CounterTags;

    /// <summary>Digital tags change on average once every 10 minutes.</summary>
    public const double DigitalChangesPerSecond = 1.0 / 600;

    public double TargetRowsPerSecond => (AnalogTags + CounterTags) * StoreRatio + DigitalTags * DigitalChangesPerSecond;

    public const string Usage = """
        ostrich-loadgen: write synthetic historian data at plant rates and measure the database.

          --connection <conn>     Npgsql connection string (default: OSTRICH_DB)
          --tags <n>              number of tags (default 40000)
          --analog-share <0..1>   share of analogue tags (default 0.75)
          --counter-share <0..1>  share of counter tags (default 0.05); the rest are digital
          --store-ratio <0..1>    share of analogue samples stored each second (default 1.0 = unfiltered)
          --duration <time>       e.g. 72h, 30m, 90s (default 72h)
          --writers <n>           parallel database writers (default 4)
          --batch <n>             rows per COPY batch (default 10000)
          --report-every <time>   metrics interval (default 10s)
          --probe-every <time>    query probe and size interval (default 60s)
          --max-lag <seconds>     pass/fail limit for write lag (default 30)
          --out <dir>             results folder (default ./loadtest-results)
          --setup-only            create the load-test tags and exit
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            o = args[i] switch
            {
                "--connection" => o with { Connection = Next() },
                "--tags" => o with { Tags = int.Parse(Next(), CultureInfo.InvariantCulture) },
                "--analog-share" => o with { AnalogShare = double.Parse(Next(), CultureInfo.InvariantCulture) },
                "--counter-share" => o with { CounterShare = double.Parse(Next(), CultureInfo.InvariantCulture) },
                "--store-ratio" => o with { StoreRatio = double.Parse(Next(), CultureInfo.InvariantCulture) },
                "--duration" => o with { Duration = ParseDuration(Next()) },
                "--writers" => o with { Writers = int.Parse(Next(), CultureInfo.InvariantCulture) },
                "--batch" => o with { BatchSize = int.Parse(Next(), CultureInfo.InvariantCulture) },
                "--report-every" => o with { ReportEvery = ParseDuration(Next()) },
                "--probe-every" => o with { ProbeEvery = ParseDuration(Next()) },
                "--max-lag" => o with { MaxLagSeconds = double.Parse(Next(), CultureInfo.InvariantCulture) },
                "--out" => o with { OutputDir = Next() },
                "--setup-only" => o with { SetupOnly = true },
                _ => throw new ArgumentException($"Unknown argument: {args[i]}"),
            };
        }

        if (string.IsNullOrWhiteSpace(o.Connection)) throw new ArgumentException("No connection string. Pass --connection or set OSTRICH_DB.");
        if (o.Tags < 1) throw new ArgumentException("--tags must be at least 1");
        if (o.AnalogShare < 0 || o.CounterShare < 0 || o.AnalogShare + o.CounterShare > 1) throw new ArgumentException("Shares must be between 0 and 1 and sum to at most 1");
        if (o.StoreRatio is <= 0 or > 1) throw new ArgumentException("--store-ratio must be in (0, 1]");
        if (o.Writers < 1 || o.BatchSize < 1) throw new ArgumentException("--writers and --batch must be at least 1");
        return o;
    }

    public static TimeSpan ParseDuration(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts) && s.Contains(':')) return ts;
        var unit = s[^1];
        var n = double.Parse(s[..^1], CultureInfo.InvariantCulture);
        return unit switch
        {
            's' => TimeSpan.FromSeconds(n),
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            'd' => TimeSpan.FromDays(n),
            _ => throw new ArgumentException($"Bad duration '{s}'. Use 90s, 30m, 72h or 3d."),
        };
    }
}
