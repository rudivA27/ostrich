using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Opc.Ua;
using Opc.Ua.Client;
using Ostrich.Core;
using Ostrich.Core.Protocol;
using StatusCode = Ostrich.Core.StatusCode;

namespace Ostrich.Collector.OpcUa;

/// <summary>
/// One OPC UA server connection: a session with subscriptions for the source's tags. Reconnects
/// with back-off; while disconnected every tag gets a Bad_NoCommunication marker so reports show
/// the gap. Values whose source timestamp is older than the subscription (the initial values the
/// server sends) are stored with the time they were received, so a tag that did not change during
/// an outage is shown as good again from the moment communication returned.
/// </summary>
public sealed class OpcUaSource : IAsyncDisposable
{
    private readonly OpcUaApp _app;
    private readonly ValuePipeline _pipeline;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Lock _lock = new();
    private readonly Dictionary<int, MonitoredItem> _items = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _subscribedAt = new();
    private readonly ConcurrentDictionary<int, byte> _badTags = new();
    private Dictionary<int, TagConfig> _desired;
    private Task? _run;
    private ISession? _session;
    private TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public OpcUaSource(SourceConfig config, OpcUaApp app, ValuePipeline pipeline, ILogger logger)
    {
        Config = config;
        _app = app;
        _pipeline = pipeline;
        _logger = logger;
        _desired = config.Tags.ToDictionary(t => t.TagId);
        Status = new SourceStatus { SourceId = config.SourceId, Name = config.Name, Tags = config.Tags.Count, State = "connecting" };
    }

    public SourceConfig Config { get; private set; }

    public SourceStatus Status { get; }

    public ISession? Session => _session;

    public void Start() => _run = Task.Run(() => RunAsync(_cts.Token));

    /// <summary>True when a change to the source needs a new session (endpoint, security, sign-in, intervals).</summary>
    public static bool NeedsReconnect(SourceConfig a, SourceConfig b) =>
        a.Endpoint != b.Endpoint || a.Enabled != b.Enabled ||
        System.Text.Json.JsonSerializer.Serialize(a.OpcUa) != System.Text.Json.JsonSerializer.Serialize(b.OpcUa);

    /// <summary>Applies a new tag list to the running session.</summary>
    public void UpdateTags(SourceConfig config)
    {
        lock (_lock)
        {
            Config = config;
            _desired = config.Tags.ToDictionary(t => t.TagId);
            Status.Name = config.Name;
            Status.Tags = config.Tags.Count;
        }
        _wake.Release();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var wasConnected = false;
            try
            {
                Status.State = "connecting";
                await ConnectAsync(ct);
                wasConnected = true;
                failures = 0;
                Status.State = "connected";
                Status.Error = null;
                Status.RejectedCertificate = null;
                Status.ConnectedSince = DateTimeOffset.UtcNow;
                _logger.LogInformation("{Source}: connected to {Endpoint} ({Product})", Config.Name, Config.Endpoint, Status.ServerProduct);

                await ApplyTagsAsync(ct);
                while (!ct.IsCancellationRequested)
                {
                    var wake = _wake.WaitAsync(ct);
                    var done = await Task.WhenAny(wake, _lost.Task);
                    if (done == _lost.Task) throw new ServiceResultException(StatusCodes.BadNoCommunication, "Connection lost (keep-alive failed).");
                    await ApplyTagsAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                failures++;
                Status.State = wasConnected ? "disconnected" : "error";
                Status.Error = Describe(ex);
                Status.ConnectedSince = null;
                if (failures == 1 || failures % 10 == 0)
                    _logger.LogWarning("{Source}: {Error}", Config.Name, Status.Error);
                // Nothing can be collected now: mark every tag (only once per outage, the filter de-duplicates).
                _pipeline.MarkNoData(_desired.Keys, DateTimeOffset.UtcNow, StatusCode.BadNoCommunication);
            }
            finally
            {
                await CloseSessionAsync();
            }

            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 2 * Math.Pow(2, Math.Min(failures, 5)))), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var s = Config.OpcUa;
        var config = await _app.CreateAsync(AcceptCertificate, ct);
        var uri = new Uri(Config.Endpoint);
        var epConfig = EndpointConfiguration.Create(config);
        epConfig.OperationTimeout = 15_000;

        EndpointDescriptionCollection endpoints;
        using (var discovery = await DiscoveryClient.CreateAsync(config, uri, epConfig, ct: ct))
        {
            endpoints = await discovery.GetEndpointsAsync(null, ct);
        }
        var mode = Enum.Parse<MessageSecurityMode>(s.SecurityMode, ignoreCase: true);
        var policy = PolicyUri(s.SecurityPolicy);
        var selected = endpoints.FirstOrDefault(e => e.SecurityMode == mode && e.SecurityPolicyUri == policy
                                                     && e.EndpointUrl?.StartsWith(uri.Scheme, StringComparison.OrdinalIgnoreCase) == true)
            ?? throw new InvalidOperationException(
                $"The server has no endpoint with security {s.SecurityMode} / {s.SecurityPolicy}. It offers: " +
                string.Join(", ", endpoints.Select(e => $"{e.SecurityMode} / {SecurityPolicies.GetDisplayName(e.SecurityPolicyUri)}").Distinct()));

        // Servers often advertise a host name the collector cannot resolve: use the configured host and port.
        if (Utils.ParseUri(selected.EndpointUrl) is { } advertised && advertised.Scheme == uri.Scheme)
            selected.EndpointUrl = new UriBuilder(advertised) { Host = uri.IdnHost, Port = uri.Port }.ToString();

        IUserIdentity identity = s.Authentication == "Username"
            ? new UserIdentity(s.Username ?? "", Encoding.UTF8.GetBytes(s.Password ?? ""))
            : new UserIdentity(new AnonymousIdentityToken());

        var endpoint = new ConfiguredEndpoint(null, selected, epConfig);
        var session = await new DefaultSessionFactory(_app.Telemetry).CreateAsync(
            config, endpoint, false, false, $"Ostrich Collector {Environment.MachineName}",
            (uint)Math.Max(10_000, s.SessionTimeoutMs), identity, null, ct);

        session.KeepAliveInterval = 5000;
        session.DeleteSubscriptionsOnClose = true;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.KeepAlive += (sender, e) =>
        {
            if (ServiceResult.IsBad(e.Status))
            {
                e.CancelKeepAlive = true;
                lost.TrySetResult();
            }
        };
        _lost = lost;

        try
        {
            var product = await session.ReadValueAsync(VariableIds.Server_ServerStatus_BuildInfo_ProductName, ct);
            Status.ServerProduct = product.Value?.ToString();
        }
        catch { Status.ServerProduct = null; }

        lock (_lock)
        {
            _items.Clear();
            _badTags.Clear();
            _session = session;
        }
    }

    private bool AcceptCertificate(X509Certificate2 cert, Opc.Ua.StatusCode error)
    {
        var s = Config.OpcUa;
        if (s.TrustedCertificates.Any(t => string.Equals(t, cert.Thumbprint, StringComparison.OrdinalIgnoreCase))) return true;
        if (s.AutoAcceptServerCertificate)
        {
            _logger.LogWarning("{Source}: automatically trusting server certificate {Subject} ({Thumbprint})", Config.Name, cert.Subject, cert.Thumbprint);
            return true;
        }
        Status.RejectedCertificate = new RejectedCertificate(cert.Thumbprint, cert.Subject, cert.NotAfter.ToUniversalTime());
        return false;
    }

    /// <summary>Brings the session's monitored items in line with the desired tags.</summary>
    private async Task ApplyTagsAsync(CancellationToken ct)
    {
        var session = _session ?? throw new ServiceResultException(StatusCodes.BadNotConnected);
        Dictionary<int, TagConfig> desired;
        lock (_lock) desired = new Dictionary<int, TagConfig>(_desired);

        // Remove items for deleted tags or tags whose address or sampling changed.
        var toRemove = _items.Where(kv => !desired.TryGetValue(kv.Key, out var t) || kv.Value.Handle is not TagConfig old || Changed(old, t)).ToList();
        foreach (var group in toRemove.Where(kv => kv.Value.Subscription is not null).GroupBy(kv => kv.Value.Subscription!))
        {
            group.Key.RemoveItems(group.Select(kv => kv.Value));
            await group.Key.ApplyChangesAsync(ct);
        }
        foreach (var kv in toRemove)
        {
            _items.Remove(kv.Key);
            _badTags.TryRemove(kv.Key, out _);
        }
        foreach (var (id, item) in _items) item.Handle = desired[id]; // filter-only changes

        // Add new items, filling subscriptions up to the per-subscription limit.
        var toAdd = desired.Values.Where(t => !_items.ContainsKey(t.TagId)).ToList();
        if (toAdd.Count > 0)
        {
            var touched = new HashSet<Subscription>();
            var max = Math.Max(100, Config.OpcUa.MaxItemsPerSubscription);
            var now = DateTimeOffset.UtcNow;
            foreach (var tag in toAdd)
            {
                NodeId nodeId;
                try
                {
                    nodeId = ResolveNodeId(session, tag.Address);
                }
                catch (Exception)
                {
                    _badTags[tag.TagId] = 0;
                    _pipeline.MarkNoData([tag.TagId], now, StatusCode.BadConfigurationError);
                    continue;
                }
                var sub = session.Subscriptions.FirstOrDefault(s => s.MonitoredItemCount < max) ?? await NewSubscriptionAsync(session, ct);
                var item = new MonitoredItem(sub.DefaultItem)
                {
                    StartNodeId = nodeId,
                    AttributeId = Attributes.Value,
                    DisplayName = tag.Name,
                    SamplingInterval = tag.SampleMs,
                    QueueSize = (uint)Math.Clamp(Math.Ceiling(Config.OpcUa.PublishingIntervalMs / (double)Math.Max(1, tag.SampleMs)) + 1, 1, 100),
                    DiscardOldest = true,
                    MonitoringMode = MonitoringMode.Reporting,
                    Filter = new DataChangeFilter { Trigger = DataChangeTrigger.StatusValue, DeadbandType = (uint)DeadbandType.None },
                    Handle = tag,
                };
                _subscribedAt[tag.TagId] = now;
                sub.AddItem(item);
                _items[tag.TagId] = item;
                touched.Add(sub);
            }
            foreach (var sub in touched) await sub.ApplyChangesAsync(ct);
            foreach (var tag in toAdd)
            {
                if (!_items.TryGetValue(tag.TagId, out var item)) continue;
                if (item.Status.Error is { } err && ServiceResult.IsBad(err))
                {
                    _badTags[tag.TagId] = 0;
                    _pipeline.MarkNoData([tag.TagId], now, new StatusCode(err.StatusCode.Code));
                    _logger.LogDebug("{Source}: tag {Tag} ({Address}): {Error}", Config.Name, tag.Name, tag.Address, err);
                }
            }
            _logger.LogInformation("{Source}: monitoring {Count} tags in {Subs} subscriptions ({Bad} not available)",
                Config.Name, _items.Count - _badTags.Count, session.SubscriptionCount, _badTags.Count);
        }
        Status.BadTags = _badTags.Count;
    }

    private static bool Changed(TagConfig a, TagConfig b) => a.Address != b.Address || a.SampleMs != b.SampleMs || a.DataType != b.DataType;

    private async Task<Subscription> NewSubscriptionAsync(ISession session, CancellationToken ct)
    {
        var interval = Math.Max(50, Config.OpcUa.PublishingIntervalMs);
        var sub = new Subscription(session.DefaultSubscription)
        {
            DisplayName = $"Ostrich {session.SubscriptionCount + 1}",
            PublishingEnabled = true,
            PublishingInterval = interval,
            KeepAliveCount = (uint)Math.Max(3, 10_000 / interval),
            LifetimeCount = (uint)Math.Max(30, 3 * Math.Max(3, 10_000 / interval) * 4),
            MinLifetimeInterval = (uint)Math.Min(uint.MaxValue, session.SessionTimeout),
            MaxNotificationsPerPublish = 0,
            Priority = 100,
            TimestampsToReturn = TimestampsToReturn.Both,
            SequentialPublishing = true,
            DisableMonitoredItemCache = true,
            FastDataChangeCallback = OnDataChange,
        };
        session.AddSubscription(sub);
        await sub.CreateAsync(ct);
        return sub;
    }

    private void OnDataChange(Subscription subscription, DataChangeNotification notification, IList<string> stringTable)
    {
        var received = DateTimeOffset.UtcNow;
        foreach (var n in notification.MonitoredItems)
        {
            var item = subscription.FindItemByClientHandle(n.ClientHandle);
            if (item?.Handle is not TagConfig tag || n.Value is null) continue;
            var ts = ValueConverter.SourceTime(n.Value, received);
            // Initial values carry the time of their last change; store them as "current at subscription time".
            if (_subscribedAt.TryGetValue(tag.TagId, out var since) && ts < since) ts = received;
            // A source clock far ahead would block later values: use the receive time instead.
            if (ts > received.AddMinutes(1)) ts = received;
            var value = ValueConverter.Convert(tag.TagId, tag.DataType, n.Value, ts);
            if (!value.Quality.IsBad) _badTags.TryRemove(tag.TagId, out _);
            _pipeline.OnValue(value);
        }
    }

    public static NodeId ResolveNodeId(ISession session, string address)
    {
        if (address.StartsWith("nsu=", StringComparison.Ordinal))
        {
            var expanded = ExpandedNodeId.Parse(address);
            var id = ExpandedNodeId.ToNodeId(expanded, session.NamespaceUris);
            if (NodeId.IsNull(id)) throw new FormatException($"Namespace of '{address}' is not on the server.");
            return id;
        }
        return NodeId.Parse(address);
    }

    private async Task CloseSessionAsync()
    {
        ISession? s;
        lock (_lock)
        {
            s = _session;
            _session = null;
            _items.Clear();
        }
        if (s is null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await s.CloseAsync(cts.Token);
        }
        catch { /* the server may be gone */ }
        finally
        {
            s.Dispose();
        }
    }

    private static string PolicyUri(string name) => name switch
    {
        "None" => SecurityPolicies.None,
        "Basic256Sha256" => SecurityPolicies.Basic256Sha256,
        "Aes128_Sha256_RsaOaep" => SecurityPolicies.Aes128_Sha256_RsaOaep,
        "Aes256_Sha256_RsaPss" => SecurityPolicies.Aes256_Sha256_RsaPss,
        _ => SecurityPolicies.GetUri(name) ?? throw new ArgumentException($"Unknown security policy {name}"),
    };

    private string Describe(Exception ex)
    {
        var msg = ex is ServiceResultException sre ? $"{StatusCodes.GetBrowseName(sre.StatusCode)}: {sre.Message}" : ex.Message;
        if (Status.RejectedCertificate is { } rc)
            msg = $"The server's certificate is not trusted ({rc.Subject}). Trust it on the Collectors page. ({msg})";
        else if (ex is ServiceResultException { StatusCode: StatusCodes.BadSecurityChecksFailed or StatusCodes.BadCertificateUntrusted })
            msg = $"The OPC UA server refused the collector's certificate: trust 'Ostrich Collector' in the server's OPC UA settings (WinCC: certificate manager; Ignition: Config > OPC UA > Security). ({msg})";
        else if (ex is ServiceResultException { StatusCode: StatusCodes.BadIdentityTokenInvalid or StatusCodes.BadIdentityTokenRejected or StatusCodes.BadUserAccessDenied })
            msg = $"The OPC UA server refused the sign-in. Check the user name and password. ({msg})";
        return msg;
    }

    /// <summary>Stops the connection. <paramref name="marker"/> is written for every tag (e.g. Bad_Shutdown).</summary>
    public async Task StopAsync(StatusCode? marker)
    {
        await _cts.CancelAsync();
        if (_run is not null) await _run;
        if (marker is { } m) _pipeline.MarkNoData(_desired.Keys, DateTimeOffset.UtcNow, m);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested) await StopAsync(null);
        _cts.Dispose();
    }
}
