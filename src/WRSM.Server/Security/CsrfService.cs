using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using WRSM.Server.Api;

namespace WRSM.Server.Security;

public sealed class CsrfService
{
    private readonly ConcurrentDictionary<string, string> _tokens = new();
    private readonly byte[] _authDisabledCsrfTokenBytes;

    public CsrfService()
    {
        // With authentication off there is no session to bind a token to, so a per-process secret is the
        // only thing a cross-site page cannot guess. It is only handed out by GET /api/v1/session.
        AuthDisabledCsrfToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        _authDisabledCsrfTokenBytes = Encoding.UTF8.GetBytes(AuthDisabledCsrfToken);
    }

    public string AuthDisabledCsrfToken { get; }

    public string CreateToken(string sessionToken)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        _tokens[sessionToken] = token;
        return token;
    }

    public bool Validate(string sessionToken, string csrfToken)
    {
        if (sessionToken == AuthGuards.AuthDisabledToken)
        {
            return CryptographicOperations.FixedTimeEquals(
                _authDisabledCsrfTokenBytes,
                Encoding.UTF8.GetBytes(csrfToken));
        }

        return _tokens.TryGetValue(sessionToken, out var expected) &&
               CryptographicOperations.FixedTimeEquals(
                   Encoding.UTF8.GetBytes(expected),
                   Encoding.UTF8.GetBytes(csrfToken));
    }

    public bool TryGetToken(string sessionToken, out string csrfToken)
    {
        return _tokens.TryGetValue(sessionToken, out csrfToken!);
    }

    public void Remove(string sessionToken)
    {
        _tokens.TryRemove(sessionToken, out _);
    }
}
