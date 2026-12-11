using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ostrich.Core;
using Ostrich.Core.Protocol;

namespace Ostrich.Collector;

/// <summary>The server refused the collector's key (deleted, rejected or not approved yet).</summary>
public sealed class CollectorNotApprovedException(string message, bool keyInvalid) : Exception(message)
{
    /// <summary>True when the key is unknown, so the collector must enrol again.</summary>
    public bool KeyInvalid { get; } = keyInvalid;
}

/// <summary>HTTP calls from the collector to the Ostrich Server.</summary>
public sealed class ServerClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly CollectorOptions _options;
    private CollectorKey? _key;

    public ServerClient(CollectorOptions options)
    {
        _options = options;
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // Try every address the server name resolves to, IPv4 first (see ServerConnector).
            ConnectCallback = ServerConnector.ConnectAsync,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = DecompressionMethods.GZip,
        };
        var url = options.ServerUrl.EndsWith('/') ? options.ServerUrl : options.ServerUrl + "/";
        _http = new HttpClient(handler) { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(100) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OstrichCollector", CollectorInfo.Version));
    }

    public Uri BaseAddress => _http.BaseAddress!;

    public CollectorKey? Key
    {
        get => _key;
        set
        {
            _key = value;
            _http.DefaultRequestHeaders.Authorization = value is null
                ? null
                : new AuthenticationHeaderValue(CollectorApi.AuthScheme, $"{value.CollectorId}.{value.Key}");
        }
    }

    public async Task<EnrolResponse> EnrolAsync(CancellationToken ct)
    {
        var req = new EnrolRequest(_options.Name, Environment.MachineName, CollectorInfo.Version);
        using var resp = await _http.PostAsJsonAsync(CollectorApi.Enrol, req, CollectorApi.Json, ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException(await ErrorText(resp, ct), null, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<EnrolResponse>(CollectorApi.Json, ct))!;
    }

    /// <summary>Gets the configuration, or null when it has not changed since <paramref name="revision"/>.</summary>
    public async Task<CollectorConfig?> GetConfigAsync(long revision, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{CollectorApi.Config}?revision={revision}", ct);
        if (resp.StatusCode == HttpStatusCode.NotModified) return null;
        await ThrowIfRefused(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<CollectorConfig>(CollectorApi.Json, ct))!;
    }

    /// <summary>Uploads one batch, already encoded with <see cref="ValueBatchCodec"/>.</summary>
    public async Task SendValuesAsync(byte[] batch, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) await gz.WriteAsync(batch, ct);
        using var content = new ByteArrayContent(ms.GetBuffer(), 0, (int)ms.Length);
        content.Headers.ContentType = new MediaTypeHeaderValue(ValueBatchCodec.ContentType);
        content.Headers.ContentEncoding.Add("gzip");
        using var resp = await _http.PostAsync(CollectorApi.Values, content, ct);
        await ThrowIfRefused(resp, ct);
    }

    public async Task SendStatusAsync(CollectorStatusReport report, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync(CollectorApi.Status, report, CollectorApi.Json, ct);
        await ThrowIfRefused(resp, ct);
    }

    /// <summary>Waits up to ~25 s for commands from the web interface (long poll).</summary>
    public async Task<List<CollectorCommand>> GetCommandsAsync(CancellationToken ct)
    {
        using var resp = await _http.GetAsync(CollectorApi.Commands, ct);
        await ThrowIfRefused(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<CollectorCommand>>(CollectorApi.Json, ct) ?? [];
    }

    public async Task SendCommandResultAsync(CommandResult result, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync($"{CollectorApi.Commands}/{result.Id}", result, CollectorApi.Json, ct);
        await ThrowIfRefused(resp, ct);
    }

    private static async Task ThrowIfRefused(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var text = await ErrorText(resp, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new CollectorNotApprovedException(text, keyInvalid: true);
        if (resp.StatusCode == HttpStatusCode.Forbidden) throw new CollectorNotApprovedException(text, keyInvalid: false);
        throw new HttpRequestException($"{(int)resp.StatusCode} {resp.ReasonPhrase}: {text}", null, resp.StatusCode);
    }

    private static async Task<string> ErrorText(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var s = await resp.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(s) ? resp.ReasonPhrase ?? resp.StatusCode.ToString() : s.Length > 500 ? s[..500] : s;
        }
        catch { return resp.StatusCode.ToString(); }
    }

    public void Dispose() => _http.Dispose();
}
