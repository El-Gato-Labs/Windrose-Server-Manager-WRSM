using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace WRSM.Server.Security;

public sealed record Session(string Token, string UserName, DateTimeOffset ExpiresAt);

public sealed class SessionStore
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly TimeSpan _ttl;

    public SessionStore(TimeSpan ttl)
    {
        _ttl = ttl;
    }

    public Session CreateSession(string userName)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var session = new Session(token, userName, DateTimeOffset.UtcNow.Add(_ttl));
        _sessions[token] = session;
        return session;
    }

    public bool TryGetSession(string token, out Session session)
    {
        session = default!;
        if (!_sessions.TryGetValue(token, out var found))
        {
            return false;
        }

        if (found.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _sessions.TryRemove(token, out _);
            return false;
        }

        session = found;
        return true;
    }

    public void Remove(string token)
    {
        _sessions.TryRemove(token, out _);
    }

    public IReadOnlyList<string> RemoveExpired()
    {
        var now = DateTimeOffset.UtcNow;
        var removed = new List<string>();
        foreach (var session in _sessions)
        {
            if (session.Value.ExpiresAt > now)
            {
                continue;
            }

            if (_sessions.TryRemove(session.Key, out _))
            {
                removed.Add(session.Key);
            }
        }

        return removed;
    }
}
