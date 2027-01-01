using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace WRSM.Server.WindrosePlus;

// Connects "localhost" over IPv4 and IPv6 loopback at the same time and keeps whichever answers first.
// The WindrosePlus dashboard is an http.sys listener registered for http://localhost:<port>/ that answers on
// 127.0.0.1 only. Windows retries a refused loopback connect for about 2 s, and .NET tries ::1 before 127.0.0.1, so
// every new connection used to stall 2 s and the short optional reads timed out. The request keeps Host: localhost,
// which http.sys requires (a 127.0.0.1 base URL is rejected with 400).
internal static class LoopbackConnector
{
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        if (!string.Equals(endpoint.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return await ConnectSocketAsync(endpoint, cancellationToken);
        }

        return await ConnectFirstAsync(
            [new IPEndPoint(IPAddress.Loopback, endpoint.Port), new IPEndPoint(IPAddress.IPv6Loopback, endpoint.Port)],
            cancellationToken);
    }

    internal static async Task<Stream> ConnectFirstAsync(IReadOnlyList<EndPoint> endpoints, CancellationToken cancellationToken)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = endpoints.Select(endpoint => ConnectSocketAsync(endpoint, race.Token)).ToList();
        var failures = new List<Exception>();
        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending);
            pending.Remove(finished);
            if (finished.IsCompletedSuccessfully)
            {
                race.Cancel();
                foreach (var loser in pending)
                {
                    _ = loser.ContinueWith(
                        static task => task.Result.Dispose(),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }

                return finished.Result;
            }

            failures.Add(finished.Exception?.GetBaseException() ?? new OperationCanceledException(cancellationToken));
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new AggregateException("Could not connect to localhost over IPv4 or IPv6.", failures);
    }

    private static async Task<Stream> ConnectSocketAsync(EndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = endpoint.AddressFamily == AddressFamily.Unspecified
            ? new Socket(SocketType.Stream, ProtocolType.Tcp)
            : new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        socket.NoDelay = true;
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
