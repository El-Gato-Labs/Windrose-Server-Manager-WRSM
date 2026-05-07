using System.Net.Http.Json;
using System.Text.Json;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

public sealed class WindrosePlusClient : IWindrosePlusClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly WrsmConfig _config;
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private string? _sessionCookie;
    private string? _sessionCookieBaseUrl;

    public WindrosePlusClient(HttpClient http, WrsmConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(http);

        _http = http;
        _config = config ?? new WrsmConfig();
    }

    public async Task<WindrosePlusHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        using var responseMessage = await SendAsync(HttpMethod.Get, "/api/health", content: null, cancellationToken);
        responseMessage.EnsureSuccessStatusCode();
        var response = await responseMessage.Content.ReadFromJsonAsync<WindrosePlusHealth>(cancellationToken: cancellationToken);
        return response ?? new WindrosePlusHealth("unknown", "");
    }

    public async Task<WindroseStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        using var responseMessage = await SendAuthenticatedAsync(HttpMethod.Get, "/api/status", contentFactory: null, cancellationToken);
        responseMessage.EnsureSuccessStatusCode();
        var response = await responseMessage.Content.ReadFromJsonAsync<WindroseStatus>(cancellationToken: cancellationToken);
        return response ?? new WindroseStatus("", "", Array.Empty<WindrosePlayer>(), new Dictionary<string, decimal>());
    }

    public async Task<IReadOnlyList<WindroseCommand>> GetCommandsAsync(CancellationToken cancellationToken = default)
    {
        return await GetAuthenticatedListAsync<WindroseCommand>("/api/commands", "commands", cancellationToken);
    }

    public async Task<IReadOnlyList<WindroseRconLogEntry>> GetRconLogAsync(CancellationToken cancellationToken = default)
    {
        return await GetAuthenticatedListAsync<WindroseRconLogEntry>("/api/rcon/log", "entries", cancellationToken);
    }

    public async Task<WindrosePakStatus> GetPakStatusAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetAuthenticatedJsonAsync<WindrosePakStatus>("/api/pak-status", cancellationToken);
        return response ?? new WindrosePakStatus(false, false, false, false, null);
    }

    public async Task<WindroseMapInfo> GetMapInfoAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetAuthenticatedJsonAsync<WindroseMapInfo>("/api/mapinfo", cancellationToken);
        return response ?? new WindroseMapInfo(false, null, null);
    }

    public async Task<WindroseLiveMap> GetLiveMapAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetAuthenticatedJsonAsync<WindroseLiveMap>("/api/livemap", cancellationToken);
        if (response is null)
        {
            return new WindroseLiveMap(Array.Empty<WindrosePlayer>());
        }

        return new WindroseLiveMap(
            response.Players,
            response.Mobs,
            WindroseMapPointMerger.Merge(response.PointsOfInterest, response.Nodes),
            response.Timestamp);
    }

    public async Task<WindroseMapTile?> GetMapTileAsync(int zoom, int x, int y, CancellationToken cancellationToken = default)
    {
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Get,
            $"/livemap/tiles/{zoom}/{x}-{y}.png",
            contentFactory: null,
            cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "image/png";
        return new WindroseMapTile(await response.Content.ReadAsByteArrayAsync(cancellationToken), contentType);
    }

    public async Task<WindroseConfigSnapshot> GetConfigAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetAuthenticatedJsonAsync<WindroseConfigSnapshot>("/api/config", cancellationToken);
        return response ?? new WindroseConfigSnapshot(new Dictionary<string, object>());
    }

    public async Task<RconResult> SendRconAsync(string command, CancellationToken cancellationToken = default)
    {
        return await SendRconRequestAsync(new { command }, cancellationToken);
    }

    public async Task<RconResult> SendRconAsync(
        string command,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken = default)
    {
        return await SendRconRequestAsync(new { command, args = args.ToArray() }, cancellationToken);
    }

    private async Task<RconResult> SendRconRequestAsync(object payload, CancellationToken cancellationToken)
    {
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Post,
            "/api/rcon",
            () => JsonContent.Create(payload),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (IsAuthenticationChallenge(response))
            {
                return new RconResult(false, "WindrosePlus authentication failed.");
            }

            return new RconResult(false, response.ReasonPhrase ?? "WindrosePlus request failed");
        }

        var body = await response.Content.ReadFromJsonAsync<RconResponse>(cancellationToken: cancellationToken);
        return new RconResult(string.Equals(body?.Status, "ok", StringComparison.OrdinalIgnoreCase), body?.Message ?? "");
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        HttpMethod method,
        string path,
        Func<HttpContent?>? contentFactory,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync(method, path, contentFactory?.Invoke(), cancellationToken);
        if (!IsAuthenticationChallenge(response))
        {
            return response;
        }

        response.Dispose();
        await LoginAsync(cancellationToken);
        return await SendAsync(method, path, contentFactory?.Invoke(), cancellationToken);
    }

    private static bool IsAuthenticationChallenge(HttpResponseMessage response)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return true;
        }

        return (int)response.StatusCode is >= 300 and <= 399
            && response.Headers.Location is { } location
            && IsLoginLocation(location);
    }

    private static bool IsLoginLocation(Uri location)
    {
        var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString;
        return string.Equals(path, "/login", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/login?", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<T?> GetAuthenticatedJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var responseMessage = await SendAuthenticatedAsync(HttpMethod.Get, path, contentFactory: null, cancellationToken);
        responseMessage.EnsureSuccessStatusCode();
        return await responseMessage.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken);
    }

    private async Task<IReadOnlyList<T>> GetAuthenticatedListAsync<T>(
        string path,
        string wrapperPropertyName,
        CancellationToken cancellationToken)
    {
        using var responseMessage = await SendAuthenticatedAsync(HttpMethod.Get, path, contentFactory: null, cancellationToken);
        responseMessage.EnsureSuccessStatusCode();
        await using var stream = await responseMessage.Content.ReadAsStreamAsync(cancellationToken);
        using var body = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = body.RootElement;

        if (root.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<T>();
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            return DeserializeList<T>(root);
        }

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(wrapperPropertyName, out var wrapped) &&
            wrapped.ValueKind == JsonValueKind.Array)
        {
            return DeserializeList<T>(wrapped);
        }

        return Array.Empty<T>();
    }

    private static IReadOnlyList<T> DeserializeList<T>(JsonElement element)
    {
        return JsonSerializer.Deserialize<IReadOnlyList<T>>(element.GetRawText(), JsonOptions) ?? Array.Empty<T>();
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        var baseUrl = ResolveBaseUrl();
        using var request = new HttpRequestMessage(method, new Uri(new Uri(baseUrl), path.TrimStart('/')));
        if (!string.IsNullOrWhiteSpace(_sessionCookie) &&
            string.Equals(_sessionCookieBaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.TryAddWithoutValidation("Cookie", _sessionCookie);
        }

        request.Content = content;
        return await _http.SendAsync(request, cancellationToken);
    }

    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_config.WindrosePlus.RconPassword))
        {
            throw new InvalidOperationException("WindrosePlus RCON password is not configured.");
        }

        await _loginLock.WaitAsync(cancellationToken);
        try
        {
            var baseUrl = ResolveBaseUrl();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["password"] = _config.WindrosePlus.RconPassword
                })
            };
            request.RequestUri = new Uri(new Uri(baseUrl), "login");
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode != System.Net.HttpStatusCode.Redirect &&
                response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                response.EnsureSuccessStatusCode();
            }

            if (!response.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                throw new InvalidOperationException("WindrosePlus login did not return a session cookie.");
            }

            var cookie = cookies.FirstOrDefault(value => value.StartsWith("wp_session=", StringComparison.Ordinal));
            if (string.IsNullOrWhiteSpace(cookie))
            {
                throw new InvalidOperationException("WindrosePlus login did not return a wp_session cookie.");
            }

            _sessionCookie = cookie.Split(';', 2)[0];
            _sessionCookieBaseUrl = baseUrl;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_config.WindrosePlus.BaseUrl) &&
            Uri.TryCreate(_config.WindrosePlus.BaseUrl, UriKind.Absolute, out var configured))
        {
            return configured.ToString().TrimEnd('/') + "/";
        }

        if (_http.BaseAddress is not null)
        {
            return _http.BaseAddress.ToString().TrimEnd('/') + "/";
        }

        throw new InvalidOperationException("WindrosePlus base URL is not configured.");
    }

    private sealed record RconResponse(string Status, string Message);
}
