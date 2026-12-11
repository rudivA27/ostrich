using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ostrich.Collector;
using Ostrich.Core;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector.Tests;

/// <summary>Collector diagnostics: buffer age, error explanations, local status file, CLI and log files.</summary>
public sealed class DiagnosticsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ostrich-diag-" + Guid.NewGuid().ToString("N")[..8]);

    private CollectorOptions Options(string serverUrl = "http://127.0.0.1:1/") => new() { DataDirectory = _dir, ServerUrl = serverUrl };

    private static byte[] Batch(int n) =>
        ValueBatchCodec.Encode(Enumerable.Range(0, n).Select(i => TagValue.FromDouble(1, DateTimeOffset.UtcNow.AddSeconds(i), i)).ToList());

    [Fact]
    public void Buffer_reports_oldest_segment_and_keeps_it_across_restarts()
    {
        var o = Options();
        var buf = new DiskBuffer(o, NullLogger<DiskBuffer>.Instance);
        Assert.Null(buf.Oldest);
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        Assert.True(buf.Append(Batch(5), 5));
        Assert.True(buf.Append(Batch(3), 3));
        Assert.Equal(2, buf.Segments);
        Assert.NotNull(buf.Oldest);
        Assert.True(buf.Oldest >= before);

        var reopened = new DiskBuffer(o, NullLogger<DiskBuffer>.Instance);
        Assert.Equal(8, reopened.Rows);
        Assert.NotNull(reopened.Oldest);
        var first = reopened.PeekOldest()!.Value;
        reopened.Remove(first.Seq);
        reopened.Remove(reopened.PeekOldest()!.Value.Seq);
        Assert.Null(reopened.Oldest);
    }

    [Fact]
    public void Explains_refused_and_timed_out_connections()
    {
        var url = new Uri("http://192.168.2.57:5080/");
        var refused = new HttpRequestException("x", new SocketException((int)SocketError.ConnectionRefused));
        Assert.Contains("not running", ConnectionProblem.Explain(refused, url));
        var timeout = new HttpRequestException("x", new SocketException((int)SocketError.TimedOut));
        Assert.Contains("firewall", ConnectionProblem.Explain(timeout, url));
        Assert.Contains("did not answer in time", ConnectionProblem.Explain(new TaskCanceledException(), url));
        var down = new HttpRequestException("503 Service Unavailable: db", null, HttpStatusCode.ServiceUnavailable);
        Assert.Contains("database", ConnectionProblem.Explain(down, url));
    }

    [Fact]
    public void State_tracks_failures_and_when_the_error_started()
    {
        var s = new CollectorState();
        s.RecordUploadFailure("a");
        var at = s.UploadErrorAt;
        Assert.NotNull(at);
        s.RecordUploadFailure("b");
        Assert.Equal(2, s.UploadFailures);
        Assert.Equal(at, s.UploadErrorAt);
        s.RecordUpload(10);
        Assert.Equal(0, s.UploadFailures);
        Assert.Null(s.UploadError);
        Assert.Null(s.UploadErrorAt);
        Assert.NotNull(s.LastUpload);
        Assert.NotNull(s.LastServerContact);
    }

    [Fact]
    public async Task Status_command_prints_buffer_and_error_from_status_file()
    {
        var o = Options();
        Directory.CreateDirectory(o.CollectorDirectory);
        var report = new CollectorStatusReport
        {
            State = "degraded", Version = "0.3.1", ServerUrl = "http://192.168.2.57:5080/", CollectorId = 3,
            BufferRows = 123_456, BufferBytes = 2_000_000, BufferCapacityBytes = 20L << 30, BufferFiles = 7,
            BufferOldest = DateTimeOffset.UtcNow.AddHours(-3), UploadFailures = 42,
            LastError = "Waiting for an engineer to approve this collector", LastErrorAt = DateTimeOffset.UtcNow.AddHours(-3),
        };
        await File.WriteAllBytesAsync(StatusReporter.StatusFile(o),
            JsonSerializer.SerializeToUtf8Bytes(new LocalStatus(DateTimeOffset.UtcNow, report), LocalStatus.Json));

        var sw = new StringWriter();
        var code = await Cli.RunAsync(["status"], o, sw);
        var text = sw.ToString();
        Assert.Equal(1, code);
        Assert.Contains("123,456 values in 7 files", text);
        Assert.Contains("3.0 h ago", text);
        Assert.Contains("42 failed attempts", text);
        Assert.Contains("Waiting for an engineer", text);
        Assert.DoesNotContain("OLD:", text);
    }

    [Fact]
    public async Task Status_command_flags_a_stale_status_file()
    {
        var o = Options();
        Directory.CreateDirectory(o.CollectorDirectory);
        await File.WriteAllBytesAsync(StatusReporter.StatusFile(o),
            JsonSerializer.SerializeToUtf8Bytes(new LocalStatus(DateTimeOffset.UtcNow.AddMinutes(-10), new CollectorStatusReport()), LocalStatus.Json));
        var sw = new StringWriter();
        await Cli.RunAsync(["status"], o, sw);
        Assert.Contains("OLD: the service is not running", sw.ToString());
    }

    [Fact]
    public async Task Test_command_reports_a_closed_port()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var sw = new StringWriter();
        var code = await Cli.RunAsync(["test"], Options($"http://127.0.0.1:{port}/"), sw);
        Assert.Equal(1, code);
        Assert.Contains($"TCP port {port} on 127.0.0.1: connection refused", sw.ToString());
    }

    [Fact]
    public async Task Test_command_passes_against_a_fake_server()
    {
        var l = new HttpListener();
        var port = FreePort();
        l.Prefixes.Add($"http://127.0.0.1:{port}/");
        l.Start();
        var o = Options($"http://127.0.0.1:{port}/");
        new KeyStore(o).Save(new CollectorKey(9, "secret", o.ServerUrl));
        var serve = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var ctx = await l.GetContextAsync();
                string body;
                if (ctx.Request.Url!.AbsolutePath == "/health") body = """{"status":"ok","database":"ok","version":"0.3.1"}""";
                else
                {
                    Assert.Equal($"{CollectorApi.AuthScheme} 9.secret", ctx.Request.Headers["Authorization"]);
                    body = JsonSerializer.Serialize(new CollectorConfig { Revision = 12 }, CollectorApi.Json);
                }
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });
        var sw = new StringWriter();
        var code = await Cli.RunAsync(["test"], o, sw);
        await serve;
        l.Stop();
        Assert.True(code == 0, sw.ToString());
        Assert.Contains("Collector key accepted (collector id 9); configuration revision 12", sw.ToString());
    }

    [Fact]
    public void Server_addresses_are_tried_IPv4_first_and_link_local_last()
    {
        var order = ServerConnector.Order([IPAddress.Parse("fe80::1913:dc8b:9234:20d4"), IPAddress.Parse("2001:db8::5"), IPAddress.Parse("192.168.2.57")]);
        Assert.Equal(["192.168.2.57", "2001:db8::5", "fe80::1913:dc8b:9234:20d4"], order.Select(a => a.ToString()));
    }

    [Fact]
    public async Task Server_client_connects_by_name_when_only_IPv4_answers()
    {
        // Listen on IPv4 only; "localhost" also resolves to ::1.
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var c = await l.AcceptTcpClientAsync();
            var s = c.GetStream();
            var buf = new byte[65536];
            var req = "";
            while (!req.Contains("\r\n\r\n")) req += System.Text.Encoding.ASCII.GetString(buf, 0, await s.ReadAsync(buf));
            await s.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray());
            return req;
        });
        using var client = new ServerClient(Options($"http://localhost:{port}/")) { Key = new CollectorKey(1, "k", "x") };
        await client.SendStatusAsync(new CollectorStatusReport(), CancellationToken.None);
        Assert.StartsWith("POST /api/collector/status", await serve);
        l.Stop();
    }

    [Fact]
    public void Explains_a_failure_on_every_address()
    {
        var inner = new HttpRequestException("Cannot connect to srv:5080 on any of 192.168.2.57, fe80::1: x", new SocketException((int)SocketError.TimedOut));
        var outer = new HttpRequestException("wrapped", inner);
        Assert.StartsWith("Cannot connect to srv:5080 on any of", ConnectionProblem.Explain(outer, new Uri("http://srv:5080/")));
    }

    [Fact]
    public void File_logger_writes_daily_files()
    {
        var logs = Path.Combine(_dir, "logs");
        using (var p = new FileLoggerProvider(logs, "collector"))
        {
            p.CreateLogger("Ostrich.Collector.Uploader").LogWarning("Cannot upload {N} values", 5);
        }
        var file = Assert.Single(Directory.GetFiles(logs, "collector-*.log"));
        Assert.Contains("WRN Uploader: Cannot upload 5 values", File.ReadAllText(file));
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* ignore */ }
    }
}
