using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>
/// Command-line diagnostics, run on the collector's computer:
/// <c>Ostrich.Collector.exe status [--watch]</c> shows what the service is doing (from its status file),
/// <c>Ostrich.Collector.exe test</c> tests the connection to the Ostrich Server step by step.
/// </summary>
public static class Cli
{
    public static bool IsCommand(string[] args) =>
        args.Length > 0 && args[0].TrimStart('-', '/').ToLowerInvariant() is "status" or "test" or "help" or "?" or "h" or "version";

    public static async Task<int> RunAsync(string[] args, CollectorOptions options, TextWriter output)
    {
        var cmd = args[0].TrimStart('-', '/').ToLowerInvariant();
        try
        {
            switch (cmd)
            {
                case "status":
                    if (args.Skip(1).Any(a => a.TrimStart('-', '/') is "watch" or "w"))
                    {
                        while (true)
                        {
                            if (!Console.IsOutputRedirected) Console.Clear();
                            Status(options, output);
                            output.WriteLine();
                            output.WriteLine("Refreshing every 5 s. Press Ctrl+C to stop.");
                            await Task.Delay(5000);
                        }
                    }
                    return Status(options, output);
                case "test":
                    return await TestAsync(options, output);
                case "version":
                    output.WriteLine($"Ostrich Collector {CollectorInfo.Version}");
                    return 0;
                default:
                    output.WriteLine($"""
                        Ostrich Collector {CollectorInfo.Version}

                          Ostrich.Collector.exe status          What the collector service is doing: server, buffer, last upload, errors.
                          Ostrich.Collector.exe status --watch  The same, refreshed every 5 seconds.
                          Ostrich.Collector.exe test            Test the connection to the Ostrich Server step by step.

                        Settings: {Path.Combine(options.DataDirectory, "collector.json")}
                        Logs:     {LogDirectory(options)}
                        Run without arguments, the program is the Windows service "Ostrich Collector".
                        """);
                    return 0;
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            output.WriteLine($"Access denied ({ex.Message}). Run this from a command prompt opened with 'Run as administrator'.");
            return 2;
        }
    }

    public static string LogDirectory(CollectorOptions options) => Path.Combine(options.DataDirectory, "logs");

    // ---------------------------------------------------------------- status

    private static int Status(CollectorOptions options, TextWriter o)
    {
        o.WriteLine($"Ostrich Collector status   ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        o.WriteLine(new string('-', 60));
        o.WriteLine($"Service:          {ServiceState()}");

        var file = StatusReporter.StatusFile(options);
        if (!File.Exists(file))
        {
            o.WriteLine($"No status file yet ({file}). The service has not run since it was upgraded to 0.3.1, or cannot write there.");
            BufferOnDisk(options, o);
            return 1;
        }
        var local = JsonSerializer.Deserialize<LocalStatus>(File.ReadAllBytes(file), LocalStatus.Json)!;
        var r = local.Report;
        var age = DateTimeOffset.UtcNow - local.WrittenAt;
        var stale = age > TimeSpan.FromSeconds(Math.Max(30, options.StatusInterval.TotalSeconds * 3));
        o.WriteLine($"Status written:   {When(local.WrittenAt)}{(stale ? "   <-- OLD: the service is not running or is stuck" : "")}");
        o.WriteLine($"State:            {r.State}");
        o.WriteLine($"Version:          {r.Version}, running since {When(r.StartedAt)}");
        o.WriteLine($"Server:           {r.ServerUrl}{(r.CollectorId is { } id ? $"  (collector id {id})" : "  (not enrolled)")}");
        o.WriteLine($"Server contact:   {When(r.LastServerContact)}");
        o.WriteLine($"Last upload:      {When(r.LastUpload)}{(r.UploadFailures > 0 ? $"   ({r.UploadFailures:N0} failed attempts in a row)" : "")}");
        o.WriteLine($"Values:           {r.ValuesPerSec:N1}/s received, {r.StoredPerSec:N1}/s kept after filtering; {r.UploadedValues:N0} uploaded since start");
        o.WriteLine();
        o.WriteLine("Store-and-forward buffer");
        o.WriteLine($"  Waiting:        {r.BufferRows:N0} values in {r.BufferFiles:N0} files, {Bytes(r.BufferBytes)} of {Bytes(r.BufferCapacityBytes)} ({Pct(r.BufferBytes, r.BufferCapacityBytes)})");
        o.WriteLine($"  Oldest:         {(r.BufferOldest is null ? "-" : When(r.BufferOldest))}");
        if (r.DroppedValues > 0) o.WriteLine($"  DROPPED:        {r.DroppedValues:N0} values since start (buffer or disk full)");
        o.WriteLine($"  Folder:         {options.BufferDirectory}");
        o.WriteLine();
        o.WriteLine("Sources");
        if (r.Sources.Count == 0) o.WriteLine("  (none: no configuration received yet)");
        foreach (var s in r.Sources)
        {
            o.WriteLine($"  {s.Name}: {s.State}, {s.Tags:N0} tags{(s.BadTags > 0 ? $", {s.BadTags:N0} not available" : "")}");
            if (s.Error is not null) o.WriteLine($"      {s.Error}");
        }
        o.WriteLine();
        o.WriteLine(r.LastError is null ? "Last error:       none" : $"Last error:       {r.LastError}{(r.LastErrorAt is { } at ? $"\n                  (since {When(at)})" : "")}");
        o.WriteLine();
        o.WriteLine($"Logs: {LogDirectory(options)}   Connection test: Ostrich.Collector.exe test");
        return r.State == "running" && !stale ? 0 : 1;
    }

    private static void BufferOnDisk(CollectorOptions options, TextWriter o)
    {
        if (!Directory.Exists(options.BufferDirectory)) return;
        var files = new DirectoryInfo(options.BufferDirectory).GetFiles("*.osv");
        if (files.Length == 0) { o.WriteLine("Buffer folder is empty."); return; }
        o.WriteLine($"Buffer folder: {files.Length:N0} files, {Bytes(files.Sum(f => f.Length))}, oldest {files.Min(f => f.LastWriteTime):yyyy-MM-dd HH:mm:ss}");
    }

    private static string ServiceState()
    {
        if (!OperatingSystem.IsWindows()) return "(Windows only)";
        try
        {
            using var sc = new System.ServiceProcess.ServiceController("OstrichCollector");
            return sc.Status.ToString();
        }
        catch (InvalidOperationException) { return "not installed"; }
    }

    // ---------------------------------------------------------------- test

    private static async Task<int> TestAsync(CollectorOptions options, TextWriter o)
    {
        var failed = false;
        void Ok(string s) => o.WriteLine($"  [ OK ] {s}");
        void Bad(string s, string hint) { failed = true; o.WriteLine($"  [FAIL] {s}"); o.WriteLine($"         -> {hint}"); }
        void Info(string s) => o.WriteLine($"  [info] {s}");

        o.WriteLine($"Ostrich Collector {CollectorInfo.Version} connection test   ({DateTime.Now:yyyy-MM-dd HH:mm:ss}, computer {Environment.MachineName})");
        o.WriteLine();

        if (!Uri.TryCreate(options.ServerUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            Bad($"Server address '{options.ServerUrl}' is not valid", $"Set Collector:ServerUrl in {Path.Combine(options.DataDirectory, "collector.json")}, e.g. http://192.168.2.57:5080/");
            return 1;
        }
        Ok($"Server address {url} (from {Path.Combine(options.DataDirectory, "collector.json")})");

        // 1. Name lookup
        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = await ServerConnector.ResolveAsync(url.Host, CancellationToken.None);
            Ok($"Name {url.Host} -> {string.Join(", ", addresses.Select(a => a.ToString()))}");
        }
        catch (Exception ex)
        {
            Bad($"Cannot resolve {url.Host}: {ex.Message}", "Use the server's IP address in collector.json, or fix DNS / the hosts file.");
            return 1;
        }

        // 2. Ping (informational: many servers block ping)
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            var reply = await ping.SendPingAsync(addresses[0], 2000);
            Info(reply.Status == System.Net.NetworkInformation.IPStatus.Success
                ? $"Ping {addresses[0]}: {reply.RoundtripTime} ms"
                : $"Ping {addresses[0]}: {reply.Status} (not an error by itself: Windows Firewall blocks ping by default)");
        }
        catch (Exception ex) { Info($"Ping {addresses[0]}: {ex.Message}"); }

        // 3. TCP port, on every address (the collector tries them in this order)
        var open = 0;
        var problems = new List<(IPAddress Address, string Text, SocketError? Code)>();
        foreach (var address in addresses)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var tcp = new TcpClient(address.AddressFamily);
                using var cts = new CancellationTokenSource(ServerConnector.PerAddressTimeout);
                await tcp.ConnectAsync(address, url.Port, cts.Token);
                Ok($"TCP port {url.Port} on {address} is open ({sw.ElapsedMilliseconds} ms)");
                open++;
            }
            catch (Exception ex)
            {
                var code = (ex as SocketException)?.SocketErrorCode;
                var text = code == SocketError.ConnectionRefused ? "connection refused" : $"no answer ({code?.ToString() ?? "timed out"})";
                problems.Add((address, text, code));
            }
        }
        foreach (var p in problems)
        {
            if (open > 0)
                Info($"TCP port {url.Port} on {p.Address}: {p.Text}. Not a problem: the collector uses an address that works{(p.Address.IsIPv6LinkLocal ? " (this is an IPv6 link-local address)" : "")}.");
            else if (p.Code == SocketError.ConnectionRefused)
                Bad($"TCP port {url.Port} on {p.Address}: connection refused",
                    "The computer answers but nothing listens on that port. On the Ostrich server check that the 'Ostrich Server' service runs (services.msc) and the port in server.json.");
            else
                Bad($"TCP port {url.Port} on {p.Address}: {p.Text}",
                    $"A firewall blocks the port or the address is wrong. On the Ostrich server check its IP address (ipconfig), its network category (Get-NetConnectionProfile) and the 'Ostrich Server (TCP {url.Port})' firewall rules.");
        }
        if (open == 0)
        {
            o.WriteLine();
            Buffer(options, o);
            return 1;
        }

        using var http = new HttpClient(new SocketsHttpHandler { ConnectCallback = ServerConnector.ConnectAsync, ConnectTimeout = TimeSpan.FromSeconds(30) })
            { BaseAddress = url, Timeout = TimeSpan.FromSeconds(30) };

        // 4. Health
        try
        {
            using var resp = await http.GetAsync("health");
            var body = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode) Ok($"Ostrich Server answers: {Trim(body)}");
            else if (resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                Bad($"Ostrich Server answers but is not healthy: {Trim(body)}", "Usually PostgreSQL is not running on the Ostrich server. Check the postgresql-x64-17 service.");
            else
                Bad($"{url}health answered {(int)resp.StatusCode} {resp.ReasonPhrase}", "This may not be an Ostrich Server. Check the address and port in collector.json.");
        }
        catch (Exception ex)
        {
            Bad($"HTTP request to {url}health failed: {ConnectionProblem.Explain(ex, url)}", "A proxy or firewall may be interfering, or the server is overloaded.");
        }

        // 5. Collector key
        var key = new KeyStore(options).Load();
        if (key is null)
        {
            Bad("This collector has no key", "The service enrols on its next start. Approve it on the Collectors page. If the page says the name is already enrolled, use 'Reset key' there.");
        }
        else
        {
            if (!string.Equals(key.ServerUrl.TrimEnd('/'), url.ToString().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                Info($"The key was issued by {key.ServerUrl}, not {url}: the service will enrol again (approve it on the Collectors page).");
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(CollectorApi.AuthScheme, $"{key.CollectorId}.{key.Key}");
            try
            {
                using var resp = await http.GetAsync($"{CollectorApi.Config}?revision=-1");
                var body = await resp.Content.ReadAsStringAsync();
                switch (resp.StatusCode)
                {
                    case HttpStatusCode.OK:
                        var cfg = JsonSerializer.Deserialize<CollectorConfig>(body, CollectorApi.Json);
                        Ok($"Collector key accepted (collector id {key.CollectorId}); configuration revision {cfg?.Revision}, {cfg?.Sources.Count} sources, {cfg?.Sources.Sum(s => s.Tags.Count)} tags");
                        break;
                    case HttpStatusCode.Unauthorized:
                        Bad($"The server does not know this collector's key (id {key.CollectorId})",
                            "The collector was deleted or its key reset on the Collectors page, or the database was restored. The service enrols again by itself; approve it on the Collectors page.");
                        break;
                    case HttpStatusCode.Forbidden:
                        Bad($"Collector {key.CollectorId}: {Trim(body)}", "Approve it on the Collectors page of the Ostrich web interface.");
                        break;
                    default:
                        Bad($"Configuration request answered {(int)resp.StatusCode}: {Trim(body)}", "See the Ostrich Server's event log on the server.");
                        break;
                }
            }
            catch (Exception ex)
            {
                Bad($"Configuration request failed: {ConnectionProblem.Explain(ex, url)}", "See the collector log for details.");
            }
        }

        o.WriteLine();
        Buffer(options, o);
        o.WriteLine();
        o.WriteLine(failed ? "Result: FAILED. Fix the first [FAIL] above." : "Result: all checks passed. If data still does not arrive, run 'Ostrich.Collector.exe status'.");
        return failed ? 1 : 0;
    }

    private static void Buffer(CollectorOptions options, TextWriter o)
    {
        o.WriteLine($"Service: {ServiceState()}");
        var file = StatusReporter.StatusFile(options);
        if (File.Exists(file))
        {
            try
            {
                var s = JsonSerializer.Deserialize<LocalStatus>(File.ReadAllBytes(file), LocalStatus.Json)!.Report;
                o.WriteLine($"Buffer:  {s.BufferRows:N0} values waiting, {Bytes(s.BufferBytes)}, oldest {(s.BufferOldest is null ? "-" : When(s.BufferOldest))}");
                o.WriteLine($"Last upload: {When(s.LastUpload)}; last error: {s.LastError ?? "none"}");
                return;
            }
            catch (Exception) { /* fall back to the folder */ }
        }
        BufferOnDisk(options, o);
    }

    // ---------------------------------------------------------------- formatting

    private static string When(DateTimeOffset? t)
    {
        if (t is null) return "never";
        var ago = DateTimeOffset.UtcNow - t.Value;
        var rel = ago.TotalSeconds < 0 ? "just now"
            : ago.TotalSeconds < 90 ? $"{ago.TotalSeconds:N0} s ago"
            : ago.TotalMinutes < 90 ? $"{ago.TotalMinutes:N0} min ago"
            : ago.TotalHours < 48 ? $"{ago.TotalHours:N1} h ago"
            : $"{ago.TotalDays:N1} days ago";
        return $"{t.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss} ({rel})";
    }

    private static string Bytes(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:N1} KB",
        < 1024L * 1024 * 1024 => $"{b / 1024.0 / 1024:N1} MB",
        _ => $"{b / 1024.0 / 1024 / 1024:N2} GB",
    };

    private static string Pct(long a, long b) => b <= 0 ? "-" : $"{100.0 * a / b:N1}%";
    private static string Trim(string s) { s = s.Trim().ReplaceLineEndings(" "); return s.Length > 300 ? s[..300] + "..." : s; }
}
