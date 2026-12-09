using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Npgsql;
using Ostrich.LoadGen;

Options options;
try
{
    if (args.Contains("--help") || args.Contains("-h")) { Console.WriteLine(Options.Usage); return 0; }
    options = Options.Parse(args);
}
catch (Exception ex) when (ex is ArgumentException or FormatException)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(Options.Usage);
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.WriteLine("Stopping..."); };

var tags = await TagSet.EnsureAsync(options, cts.Token);
Console.WriteLine($"{tags.Count:N0} tags ready: {options.AnalogTags:N0} analogue, {options.CounterTags:N0} counters, {options.DigitalTags:N0} digital.");
if (options.SetupOnly) return 0;

Directory.CreateDirectory(options.OutputDir);
var runId = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
var csvPath = Path.Combine(options.OutputDir, $"metrics-{runId}.csv");
var summaryPath = Path.Combine(options.OutputDir, $"summary-{runId}.json");

Console.WriteLine($"Target {options.TargetRowsPerSecond:N0} rows/s for {options.Duration} with {options.Writers} writers. Metrics: {csvPath}");

var metrics = new Metrics();
var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 2);
var end = start + options.Duration;

var writers = Enumerable.Range(0, options.Writers)
    .Select(w => new Writer(w, tags.Where((_, i) => i % options.Writers == w).ToList(), options, metrics))
    .ToList();

var reporter = new Reporter(options, metrics, tags);
using var reportCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
var reportTask = reporter.RunAsync(csvPath, reportCts.Token);

try
{
    await Task.WhenAll(writers.Select(w => w.RunAsync(start, end, cts.Token)));
}
catch (OperationCanceledException)
{
}
reportCts.Cancel();
await reportTask;

// Summary and pass/fail. The first minute is warm-up and is not judged.
var judged = reporter.Samples.Where(s => s.At >= start.AddMinutes(1)).ToList();
if (judged.Count == 0) judged = reporter.Samples;
var elapsed = DateTimeOffset.UtcNow - start;
var avgRate = metrics.Rows / Math.Max(1, elapsed.TotalSeconds);
var maxLag = judged.Count == 0 ? 0 : judged.Max(s => s.LagSeconds);

long rawBytes = 0, compressedBytes = 0;
try
{
    await using var conn = new NpgsqlConnection(options.Connection);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
        "SELECT COALESCE(sum(before_compression_total_bytes),0)::bigint, COALESCE(sum(after_compression_total_bytes),0)::bigint FROM chunk_compression_stats('ostrich.tag_value') WHERE compression_status = 'Compressed'", conn);
    await using var r = await cmd.ExecuteReaderAsync();
    if (await r.ReadAsync()) { rawBytes = r.GetInt64(0); compressedBytes = r.GetInt64(1); }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[summary] compression stats unavailable: {ex.Message}");
}

var passed = avgRate >= options.TargetRowsPerSecond * 0.99 && maxLag <= options.MaxLagSeconds && metrics.Errors == 0;
var summary = new
{
    run = runId,
    machine = Environment.MachineName,
    os = RuntimeInformation.OSDescription,
    cpus = Environment.ProcessorCount,
    started_utc = start,
    duration_s = Math.Round(elapsed.TotalSeconds),
    tags = options.Tags,
    store_ratio = options.StoreRatio,
    writers = options.Writers,
    batch = options.BatchSize,
    target_rows_per_s = Math.Round(options.TargetRowsPerSecond),
    avg_rows_per_s = Math.Round(avgRate),
    rows_total = metrics.Rows,
    batch_errors = metrics.Errors,
    max_lag_s = Math.Round(maxLag, 1),
    batch_p95_ms_worst = judged.Count == 0 ? 0 : Math.Round(judged.Max(s => s.P95Ms), 1),
    db_bytes = judged.Count == 0 ? 0 : judged[^1].DbBytes,
    compression_ratio = compressedBytes > 0 ? Math.Round((double)rawBytes / compressedBytes, 1) : (double?)null,
    probe_1tag_1h_ms_worst = judged.Count == 0 ? 0 : Math.Round(judged.Max(s => s.ProbeHourMs), 1),
    probe_100tags_10min_ms_worst = judged.Count == 0 ? 0 : Math.Round(judged.Max(s => s.Probe100TagsMs), 1),
    passed,
};
await File.WriteAllTextAsync(summaryPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));

Console.WriteLine();
Console.WriteLine($"{(passed ? "PASS" : "FAIL")}: {avgRate:N0} rows/s average (target {options.TargetRowsPerSecond:N0}), max lag {maxLag:F1} s, {metrics.Errors} batch errors.");
Console.WriteLine($"Summary: {summaryPath}");
return passed ? 0 : 1;
