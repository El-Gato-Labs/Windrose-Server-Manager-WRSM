using WRSM.Server.Operations;

namespace WRSM.Server.Api;

// The optional X-WRSM-Server-Id request header on lifecycle and mod writes. A client that confirmed an action for a server
// names it here, and the action is refused instead of running against whichever server is active by the time the
// request arrives. A request without the header behaves as before.
public static class ServerIdentityGuard
{
    public const string HeaderName = "X-WRSM-Server-Id";

    public const string EmptyHeaderMessage = HeaderName + " must not be empty.";

    // Returns the response to send when the header is present but unusable; otherwise null and expectedServerId is
    // the trimmed id, or null when the header was not sent.
    public static IResult? TryRead(HttpContext http, out string? expectedServerId)
    {
        expectedServerId = null;
        if (!http.Request.Headers.TryGetValue(HeaderName, out var values))
        {
            return null;
        }

        var value = values.ToString().Trim();
        if (value.Length == 0)
        {
            return Results.BadRequest(new { error = EmptyHeaderMessage });
        }

        expectedServerId = value;
        return null;
    }

    public static IResult ChangedResponse()
    {
        return Results.Conflict(new { error = ActiveServerIdentity.ChangedMessage });
    }
}
