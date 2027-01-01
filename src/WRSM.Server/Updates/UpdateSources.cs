using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WRSM.Server.Config;
using WRSM.Server.Operations;

namespace WRSM.Server.Updates;

public interface IUpdateSources
{
    // The newest public game build on Steam. Throws InvalidOperationException with a readable reason when it cannot be read.
    Task<string> ReadLatestGameBuildAsync(CancellationToken cancellationToken);

    // The newest WindrosePlus release, without the leading "v".
    Task<string> ReadLatestWindrosePlusVersionAsync(CancellationToken cancellationToken);
}

public sealed class UpdateSources : IUpdateSources
{
    private static readonly TimeSpan SteamCmdTimeout = TimeSpan.FromMinutes(3);
    private static readonly Uri LatestWindrosePlusRelease =
        new("https://api.github.com/repos/HumanGenome/WindrosePlus/releases/latest");

    private readonly HttpClient _http;
    private readonly WrsmConfig _config;

    public UpdateSources(HttpClient http, WrsmConfig config)
    {
        _http = http;
        _config = config;
    }

    public async Task<string> ReadLatestGameBuildAsync(CancellationToken cancellationToken)
    {
        var steamCmd = _config.Operations.SteamCmdPath;
        if (string.IsNullOrWhiteSpace(steamCmd) || !File.Exists(steamCmd))
        {
            throw new InvalidOperationException("SteamCMD is not installed yet. WRSM installs it with the first server install or update.");
        }

        var appId = _config.Operations.SteamAppId;
        var startInfo = new ProcessStartInfo
        {
            FileName = steamCmd,
            WorkingDirectory = Path.GetDirectoryName(steamCmd) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "+login", "anonymous", "+app_info_update", "1", "+app_info_print", appId, "+quit" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        var output = new StringBuilder();
        try
        {
            await SteamCmdLock.RunAsync(
                startInfo,
                line =>
                {
                    lock (output)
                    {
                        output.AppendLine(line);
                    }
                },
                SteamCmdTimeout,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
        {
            throw new InvalidOperationException($"SteamCMD could not be run: {ex.Message}", ex);
        }

        string text;
        lock (output)
        {
            text = output.ToString();
        }

        return SteamManifest.ParsePublicBuildId(text, appId)
            ?? throw new InvalidOperationException("SteamCMD did not report the current build.");
    }

    public async Task<string> ReadLatestWindrosePlusVersionAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestWindrosePlusRelease);
            request.Headers.TryAddWithoutValidation("User-Agent", "WRSM");
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var response = await _http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return document.RootElement.TryGetProperty("tag_name", out var tag) && tag.GetString() is { Length: > 0 } name
                ? name.TrimStart('v', 'V')
                : throw new InvalidOperationException("GitHub did not report the current WindrosePlus release.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new InvalidOperationException("GitHub could not be reached to check for a WindrosePlus release.", ex);
        }
    }
}
