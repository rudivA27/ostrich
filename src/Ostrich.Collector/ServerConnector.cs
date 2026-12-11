using System.Net;
using System.Net.Sockets;

namespace Ostrich.Collector;

/// <summary>
/// Opens TCP connections to the Ostrich Server. A server name can resolve to several addresses,
/// often an IPv6 link-local one first (fe80::...), on which the server's firewall rules may not
/// answer. The default connect then waits out its whole timeout on that address. Here every
/// address is tried in turn, IPv4 first, each with its own short timeout.
/// </summary>
public static class ServerConnector
{
    public static readonly TimeSpan PerAddressTimeout = TimeSpan.FromSeconds(4);

    /// <summary>Addresses in the order they are tried: IPv4, then global IPv6, then link-local IPv6.</summary>
    public static IReadOnlyList<IPAddress> Order(IEnumerable<IPAddress> addresses) =>
        addresses.Distinct()
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : a.IsIPv6LinkLocal ? 2 : 1)
            .ToList();

    public static async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct) =>
        Order(IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, ct));

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var ep = context.DnsEndPoint;
        var addresses = await ResolveAsync(ep.Host, ct);
        if (addresses.Count == 0) throw new SocketException((int)SocketError.HostNotFound);
        var errors = new List<Exception>();
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(PerAddressTimeout);
                await socket.ConnectAsync(new IPEndPoint(address, ep.Port), attempt.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
                errors.Add(new SocketException((int)SocketError.TimedOut, $"{address}: no answer within {PerAddressTimeout.TotalSeconds:N0} s"));
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                errors.Add(ex);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        // Report the IPv4 failure (tried first) when there is one: it is the one that matters on most sites.
        var first = errors.OfType<SocketException>().FirstOrDefault() ?? new SocketException((int)SocketError.TimedOut);
        throw new HttpRequestException(
            $"Cannot connect to {ep.Host}:{ep.Port} on any of {string.Join(", ", addresses)}: {string.Join("; ", errors.Select(e => e.Message))}", first);
    }
}
