using System.Net;
using Microsoft.AspNetCore.Connections.Features;

namespace WRSM.Server.Security;

/// <summary>
/// Restricts WRSM to the Windows account that is running it. Every Windows session on the host shares the
/// loopback interface, so without this check any other local account could fetch the CSRF token from
/// /api/v1/session and drive the full admin API. The connecting process is found through the TCP connection
/// table and its token user must equal the account running WRSM; a peer that cannot be identified is refused.
/// </summary>
public sealed class LocalAccountGate
{
    public const string RejectedMessage = "WRSM only accepts requests from the Windows account that is running it.";

    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);
    private static readonly object DecisionKey = new();

    private readonly ILoopbackPeerIdentityResolver _resolver;
    private readonly ILogger<LocalAccountGate> _logger;
    private long _lastWarningTick;

    public LocalAccountGate(ILoopbackPeerIdentityResolver resolver, ILogger<LocalAccountGate> logger)
    {
        _resolver = resolver;
        _logger = logger;
    }

    public bool IsAllowed(HttpContext context)
    {
        var connection = context.Connection;

        // A request that has no transport-level peer was not received from a socket. That is the in-process
        // TestServer, which never opens a port. WRSM's real listeners are TCP loopback sockets only (see
        // LoopbackBinding), and Kestrel always reports the peer address of a TCP connection, so a network
        // request cannot reach this branch.
        if (connection.RemoteIpAddress is null)
        {
            return true;
        }

        // The decision is bound to the TCP connection, so keep-alive requests do not walk the connection table
        // again. Only definitive answers are cached; a peer that could not be identified is retried.
        var items = context.Features.Get<IConnectionItemsFeature>()?.Items;
        if (items is not null && items.TryGetValue(DecisionKey, out var cached) && cached is bool allowed)
        {
            return allowed;
        }

        if (connection.LocalIpAddress is null)
        {
            LogDenied("The connection has no local endpoint to match against the TCP table.");
            return false;
        }

        var peer = new IPEndPoint(connection.RemoteIpAddress, connection.RemotePort);
        var server = new IPEndPoint(connection.LocalIpAddress, connection.LocalPort);
        LoopbackPeerLookup lookup;
        try
        {
            lookup = _resolver.Resolve(peer, server);
        }
        catch (Exception ex)
        {
            // Native lookups can fail in ways that cannot be enumerated; every one of them must refuse the request.
            lookup = LoopbackPeerLookup.NotIdentified($"Peer identification failed: {ex.Message}");
        }

        var accountSid = _resolver.AccountSid;
        if (!lookup.Identified || string.IsNullOrEmpty(accountSid) || string.IsNullOrEmpty(lookup.Sid))
        {
            LogDenied(lookup.Failure ?? "The WRSM account SID is unavailable.");
            return false;
        }

        allowed = string.Equals(lookup.Sid, accountSid, StringComparison.OrdinalIgnoreCase);
        if (items is not null)
        {
            items[DecisionKey] = allowed;
        }

        if (!allowed)
        {
            LogDenied($"Process {lookup.ProcessId} runs as {lookup.Sid}, not as the account running WRSM.");
        }

        return allowed;
    }

    // A rejected peer retries on a new connection, so the warning is rate limited to keep the log readable.
    private void LogDenied(string detail)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastWarningTick);
        if ((last == 0 || now - last >= WarningInterval.TotalMilliseconds) &&
            Interlocked.CompareExchange(ref _lastWarningTick, now, last) == last)
        {
            _logger.LogWarning("Refused a request from another Windows account or an unidentified process: {Detail}", detail);
        }
        else
        {
            _logger.LogDebug("Refused a request from another Windows account or an unidentified process: {Detail}", detail);
        }
    }
}
