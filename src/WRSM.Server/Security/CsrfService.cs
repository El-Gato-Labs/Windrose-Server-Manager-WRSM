using System.Collections.Concurrent;
using System.Security.Cryptography;
using WRSM.Server.Api;

namespace WRSM.Server.Security;

public sealed class CsrfService
{
    private readonly ConcurrentDictionary<string, string> _tokens = new();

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
            return csrfToken == AuthGuards.AuthDisabledToken;
        }

        return _tokens.TryGetValue(sessionToken, out var expected) &&
               CryptographicOperations.FixedTimeEquals(
                   System.Text.Encoding.UTF8.GetBytes(expected),
                   System.Text.Encoding.UTF8.GetBytes(csrfToken));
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
