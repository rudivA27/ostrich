using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ostrich.Collector;
using Ostrich.Collector.OpcUa;
using Ostrich.Core;
using Ostrich.Core.Filtering;
using Ostrich.Core.Protocol;
using Ostrich.OpcUaSim;

namespace Ostrich.Collector.Tests;

/// <summary>End-to-end tests of the OPC UA driver against the Ostrich simulator, in process.</summary>
public sealed class OpcUaSourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ostrich-test-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ILoggerFactory _loggers = NullLoggerFactory.Instance;

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private SimOptions Sim(int port) => new() { Port = port, Lines = 2, RateMs = 200, PkiDirectory = Path.Combine(_dir, "sim-pki") };

    private CollectorOptions Collector() => new() { DataDirectory = Path.Combine(_dir, "data") };

    private static string Ns(string id) => $"nsu={SimOptions.NamespaceUri};s={id}";

    private static List<TagConfig> Tags() =>
    [
        new() { TagId = 1, Name = "level", Address = Ns("Line1.Tank1.Level"), DataType = TagDataType.Double, SampleMs = 200,
                Filter = new FilterSettings { Mode = LogMode.All } },
        new() { TagId = 2, Name = "running", Address = Ns("Line1.Pump1.Running"), DataType = TagDataType.Bool, SampleMs = 200,
                Filter = new FilterSettings { Mode = LogMode.OnChange } },
        new() { TagId = 3, Name = "batch", Address = Ns("Line1.BatchId"), DataType = TagDataType.String, SampleMs = 200,
                Filter = new FilterSettings { Mode = LogMode.OnChange } },
        new() { TagId = 4, Name = "mode", Address = Ns("Line1.Mode"), DataType = TagDataType.Long, SampleMs = 200,
                Filter = new FilterSettings { Mode = LogMode.OnChange } },
        new() { TagId = 5, Name = "missing", Address = Ns("Line1.DoesNotExist"), DataType = TagDataType.Double, SampleMs = 200,
                Filter = new FilterSettings { Mode = LogMode.All } },
        new() { TagId = 6, Name = "setpoint", Address = Ns("Static.Setpoint"), DataType = TagDataType.Double, SampleMs = 200,
                Filter = new FilterSettings { Mode = LogMode.Filtered, CompDev = 0.1 } },
    ];

    private static SourceConfig Source(int port, string mode = "None", string policy = "None", string auth = "Anonymous") => new()
    {
        SourceId = 1, Name = "sim", Endpoint = $"opc.tcp://localhost:{port}/",
        OpcUa = new OpcUaSettings
        {
            SecurityMode = mode, SecurityPolicy = policy, Authentication = auth, Username = "ostrich", Password = "ostrich",
            PublishingIntervalMs = 200, AutoAcceptServerCertificate = true,
        },
        Tags = Tags(),
    };

    private static async Task<List<TagValue>> Drain(ValuePipeline p, TimeSpan wait)
    {
        await Task.Delay(wait);
        var list = new List<TagValue>();
        while (p.Output.TryRead(out var v)) list.Add(v);
        return list;
    }

    private static async Task WaitFor(Func<bool> cond, TimeSpan timeout, string what)
    {
        var until = DateTime.UtcNow + timeout;
        while (!cond())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException(what);
            await Task.Delay(100);
        }
    }

    [Theory]
    [InlineData("None", "None", "Anonymous")]
    [InlineData("SignAndEncrypt", "Basic256Sha256", "Username")]
    public async Task CollectsTypedValuesWithQuality(string mode, string policy, string auth)
    {
        var port = FreePort();
        var (app, _) = await SimServer.StartAsync(Sim(port), _loggers);
        var pipeline = new ValuePipeline();
        var src = Source(port, mode, policy, auth);
        pipeline.Configure(src.Tags);
        var opc = new OpcUaApp(Collector(), _loggers);
        var source = new OpcUaSource(src, opc, pipeline, NullLogger.Instance);
        try
        {
            source.Start();
            await WaitFor(() => source.Status.State == "connected", TimeSpan.FromSeconds(30), $"connect: {source.Status.Error}");
            var values = await Drain(pipeline, TimeSpan.FromSeconds(3));

            Assert.Equal("Ostrich OPC UA Simulator", source.Status.ServerProduct);
            Assert.True(values.Count(v => v.TagId == 1) >= 5, "level updates");
            Assert.All(values.Where(v => v.TagId == 1), v => { Assert.True(v.Quality.IsGood); Assert.NotNull(v.Double); });
            Assert.True(values.Any(v => v.TagId == 2 && v.Bool is not null), string.Join("\n", values.Where(v => v.TagId != 1).Select(v => v.ToString())));
            Assert.Contains(values, v => v.TagId == 3 && v.Text is not null && v.Text.StartsWith("B01-"));
            Assert.Contains(values, v => v.TagId == 4 && v.Long is not null);
            var missing = Assert.Single(values, v => v.TagId == 5);
            Assert.True(missing.Quality.IsBad);
            Assert.Equal(1, source.Status.BadTags);
            // A static value is stored once, stamped with the subscription time (not its old change time).
            var sp = Assert.Single(values, v => v.TagId == 6);
            Assert.Equal(4.5, sp.Double);
            Assert.True(DateTimeOffset.UtcNow - sp.Timestamp < TimeSpan.FromSeconds(10));

            // Browse for the tag import.
            var top = await OpcUaBrowser.BrowseAsync(source.Session!, null, false, 100, CancellationToken.None);
            var plant = Assert.Single(top.Nodes, n => n.DisplayName == "Plant");
            var tree = await OpcUaBrowser.BrowseAsync(source.Session!, plant.NodeId, true, 1000, CancellationToken.None);
            var level = Assert.Single(tree.Nodes, n => n.Path == "Line1/Tank1/Level");
            Assert.Equal(Ns("Line1.Tank1.Level"), level.NodeId);
            Assert.Equal("Double", level.DataType);
            Assert.Equal("%", level.Unit);
            Assert.Equal(0, level.RangeLow);
            Assert.Equal(100, level.RangeHigh);
            Assert.Equal(2 * 8 + 2, tree.Nodes.Count);
        }
        finally
        {
            await source.StopAsync(null);
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task SelectsMoreThanFiveThousandValuesInOneTreeBrowse()
    {
        // Rudi could only add 5,000 tags at a time: "select everything below this folder" stopped there.
        var port = FreePort();
        var sim = Sim(port);
        sim.Lines = 40;
        sim.Bulk = 12_000;
        var (app, _) = await SimServer.StartAsync(sim, _loggers);
        var src = Source(port);
        var pipeline = new ValuePipeline();
        pipeline.Configure(src.Tags);
        var opc = new OpcUaApp(Collector(), _loggers);
        var source = new OpcUaSource(src, opc, pipeline, NullLogger.Instance);
        try
        {
            source.Start();
            await WaitFor(() => source.Status.State == "connected", TimeSpan.FromSeconds(30), $"connect: {source.Status.Error}");
            var top = await OpcUaBrowser.BrowseAsync(source.Session!, null, false, CollectorCommand.MaxListNodes, CancellationToken.None);
            var plant = Assert.Single(top.Nodes, n => n.DisplayName == "Plant");
            var tree = await OpcUaBrowser.BrowseAsync(source.Session!, plant.NodeId, true, CollectorCommand.MaxTreeNodes, CancellationToken.None);
            Assert.False(tree.Truncated);
            Assert.Equal(12_000 + 40 * 8 + 2, tree.Nodes.Count);
            Assert.Equal(12_000, tree.Nodes.Count(n => n.Path.StartsWith("Bulk/") && n.DataType == "Double"));
            Assert.Contains(tree.Nodes, n => n.Path == "Line40/Tank1/Level" && n.RangeHigh == 100);

            // The result travels to the server as JSON; make sure it stays well under the endpoint's limit.
            var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(tree, CollectorApi.Json);
            Assert.True(json.Length < 12_000 * 1024, $"{json.Length:N0} bytes");
        }
        finally
        {
            await source.StopAsync(null);
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task MarksNoCommunicationAndRecoversAfterServerRestart()
    {
        var port = FreePort();
        var (app, _) = await SimServer.StartAsync(Sim(port), _loggers);
        var pipeline = new ValuePipeline();
        var src = Source(port);
        pipeline.Configure(src.Tags);
        var source = new OpcUaSource(src, new OpcUaApp(Collector(), _loggers), pipeline, NullLogger.Instance);
        source.Start();
        try
        {
            await WaitFor(() => source.Status.State == "connected", TimeSpan.FromSeconds(30), "first connect");
            await Drain(pipeline, TimeSpan.FromSeconds(1));

            await app.StopAsync();
            await WaitFor(() => source.Status.State != "connected", TimeSpan.FromSeconds(40), "notice the outage");
            var during = await Drain(pipeline, TimeSpan.FromSeconds(1));
            var marker = Assert.Single(during, v => v.TagId == 6 && !v.HasValue);
            Assert.Equal(StatusCode.BadNoCommunication, marker.Quality);

            (app, _) = await SimServer.StartAsync(Sim(port), _loggers);
            await WaitFor(() => source.Status.State == "connected", TimeSpan.FromSeconds(90), $"reconnect: {source.Status.Error}");
            var after = await Drain(pipeline, TimeSpan.FromSeconds(2));
            var back = Assert.Single(after, v => v.TagId == 6);
            Assert.True(back.Quality.IsGood);
            Assert.True(back.Timestamp > marker.Timestamp, "static value is stamped after the outage marker");
        }
        finally
        {
            await source.StopAsync(null);
            await app.StopAsync();
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }
}
