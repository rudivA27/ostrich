using System.Net;
using System.Net.Sockets;

namespace Ostrich.Collector;

/// <summary>Turns network exceptions into short messages that say what to check.</summary>
public static class ConnectionProblem
{
    public static string Explain(Exception ex, Uri server)
    {
        var target = $"{server.Host}:{server.Port}";
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is HttpRequestException multi && multi.Message.StartsWith("Cannot connect to", StringComparison.Ordinal))
                return multi.Message + ". A firewall may block the port, or the server is off.";
        var socket = Find<SocketException>(ex);
        if (socket is not null)
        {
            return socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused =>
                    $"{target} refused the connection: the Ostrich Server service is not running there, or listens on another port.",
                SocketError.TimedOut =>
                    $"No answer from {target}: a firewall is blocking the port, or the address is wrong or the server is off.",
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain =>
                    $"Cannot find the server name '{server.Host}' (DNS). Use its IP address in collector.json, or fix DNS.",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable =>
                    $"No network route to {target}: check the network cable, IP settings and gateway.",
                SocketError.ConnectionReset or SocketError.ConnectionAborted =>
                    $"The connection to {target} was cut off ({socket.SocketErrorCode}): a firewall, proxy or the server dropped it.",
                _ => $"Network error talking to {target}: {socket.SocketErrorCode} ({socket.Message})",
            };
        }
        if (ex is TaskCanceledException or OperationCanceledException || Find<TimeoutException>(ex) is not null)
            return $"{target} did not answer in time: the server is overloaded, or a firewall drops the traffic.";
        if (ex is CollectorNotApprovedException na) return na.Message;
        if (ex is HttpRequestException { StatusCode: { } code } h)
        {
            return code switch
            {
                HttpStatusCode.ServiceUnavailable or HttpStatusCode.InternalServerError =>
                    $"The Ostrich Server answered {(int)code}: it is running but has a problem (often the database is down). {h.Message}",
                HttpStatusCode.NotFound =>
                    $"{server} answered 404: this is not an Ostrich Server, or the address in collector.json is wrong.",
                _ => h.Message,
            };
        }
        return ex.InnerException is null ? ex.Message : $"{ex.Message} ({ex.InnerException.Message})";
    }

    private static T? Find<T>(Exception? ex) where T : Exception
    {
        for (; ex is not null; ex = ex.InnerException) if (ex is T t) return t;
        return null;
    }
}
