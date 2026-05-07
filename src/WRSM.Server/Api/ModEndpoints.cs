using System.Text.Json;
using System.Text.RegularExpressions;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static partial class ModEndpoints
{
    private const string ModsRelativeDirectory = @"R5\Content\Paks\~mods";
    private const string DisabledSuffix = ".disabled";
    private static readonly string[] CompanionExtensions = [".ucas", ".utoc"];

    public static void MapModEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/mods", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            var modDirectory = GetModDirectory(config);
            return Results.Ok(new ModListResponse(modDirectory, ListMods(modDirectory)));
        });

        app.MapPut("/api/v1/mods/{fileName}/enabled", async (
            HttpContext http,
            string fileName,
            JsonElement request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            AuditLog audit,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out var token, out var session))
            {
                return Results.Unauthorized();
            }

            if (!http.Request.Headers.TryGetValue("X-WRSM-CSRF", out var csrfToken) ||
                !csrf.Validate(token, csrfToken.ToString()))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!TryReadEnabled(request, out var enabled, out var error))
            {
                return Results.BadRequest(new { error });
            }

            if (!TryValidateModFileName(fileName, out var safeFileName))
            {
                return Results.BadRequest(new { error = "Mod file name must be a .pak or .pak.disabled file in the mods directory." });
            }

            var modDirectory = GetModDirectory(config);
            if (!Directory.Exists(modDirectory) ||
                !TryResolvePath(modDirectory, safeFileName, out var sourcePath) ||
                !File.Exists(sourcePath))
            {
                return Results.NotFound(new { error = "Mod file was not found." });
            }

            var sourceEnabled = IsEnabledPak(safeFileName);
            if (sourceEnabled == enabled)
            {
                return Results.Ok(new ModListResponse(modDirectory, ListMods(modDirectory)));
            }

            var baseName = GetBaseName(safeFileName);
            var targetName = enabled ? $"{baseName}.pak" : $"{baseName}.pak{DisabledSuffix}";
            if (!TryResolvePath(modDirectory, targetName, out var targetPath))
            {
                return Results.BadRequest(new { error = "Mod target path is invalid." });
            }

            if (File.Exists(targetPath))
            {
                return Results.Conflict(new { error = "A mod file already exists at the target state." });
            }

            try
            {
                File.Move(sourcePath, targetPath);
                ToggleCompanions(modDirectory, baseName, enabled);
            }
            catch (IOException)
            {
                return Results.Conflict(new { error = "Mod state could not be changed because a target file already exists or is locked." });
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(
                    new { error = "WRSM does not have permission to change this mod." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "mods.enabled.update",
                    safeFileName,
                    true,
                    enabled ? "enabled" : "disabled",
                    0),
                ct);

            return Results.Ok(new ModListResponse(modDirectory, ListMods(modDirectory)));
        });
    }

    private static string GetModDirectory(WrsmConfig config)
    {
        return string.IsNullOrWhiteSpace(config.Operations.GameDirectory)
            ? ""
            : Path.Combine(config.Operations.GameDirectory, ModsRelativeDirectory);
    }

    private static IReadOnlyList<ModInfoResponse> ListMods(string modDirectory)
    {
        if (string.IsNullOrWhiteSpace(modDirectory) || !Directory.Exists(modDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(modDirectory, "*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name) && (IsEnabledPak(name) || IsDisabledPak(name)))
            .Select(name => CreateModResponse(modDirectory, name!))
            .OrderByDescending(mod => mod.Enabled)
            .ThenBy(mod => mod.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static ModInfoResponse CreateModResponse(string modDirectory, string fileName)
    {
        var baseName = GetBaseName(fileName);
        var primary = Path.Combine(modDirectory, fileName);
        var companions = FindCompanionFiles(modDirectory, baseName, IsEnabledPak(fileName));
        var primaryInfo = new FileInfo(primary);
        var size = primaryInfo.Exists ? primaryInfo.Length : 0;
        foreach (var companion in companions)
        {
            var companionInfo = new FileInfo(Path.Combine(modDirectory, companion));
            if (companionInfo.Exists)
            {
                size += companionInfo.Length;
            }
        }

        var nexusModId = TryReadNexusModId(baseName, out var modId) ? modId : (int?)null;
        var nexusUrl = nexusModId is null
            ? null
            : $"https://www.nexusmods.com/windrose/mods/{nexusModId.Value}";

        return new ModInfoResponse(
            fileName,
            BuildDisplayName(baseName),
            IsEnabledPak(fileName),
            size,
            primaryInfo.Exists ? primaryInfo.CreationTimeUtc : null,
            companions,
            nexusModId,
            nexusUrl);
    }

    private static void ToggleCompanions(string modDirectory, string baseName, bool enabled)
    {
        foreach (var extension in CompanionExtensions)
        {
            var sourceName = enabled
                ? $"{baseName}{extension}{DisabledSuffix}"
                : $"{baseName}{extension}";
            var targetName = enabled
                ? $"{baseName}{extension}"
                : $"{baseName}{extension}{DisabledSuffix}";

            var sourcePath = Path.Combine(modDirectory, sourceName);
            var targetPath = Path.Combine(modDirectory, targetName);
            if (File.Exists(sourcePath) && !File.Exists(targetPath))
            {
                File.Move(sourcePath, targetPath);
            }
        }
    }

    private static IReadOnlyList<string> FindCompanionFiles(string modDirectory, string baseName, bool enabled)
    {
        var result = new List<string>();
        foreach (var extension in CompanionExtensions)
        {
            var candidate = enabled
                ? $"{baseName}{extension}"
                : $"{baseName}{extension}{DisabledSuffix}";
            if (File.Exists(Path.Combine(modDirectory, candidate)))
            {
                result.Add(candidate);
            }
        }

        return result;
    }

    private static bool TryReadEnabled(JsonElement request, out bool enabled, out string error)
    {
        enabled = false;
        error = "";
        if (request.ValueKind != JsonValueKind.Object ||
            !request.TryGetProperty("enabled", out var enabledElement) ||
            enabledElement.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            error = "enabled must be a boolean.";
            return false;
        }

        enabled = enabledElement.GetBoolean();
        return true;
    }

    private static bool TryValidateModFileName(string fileName, out string safeFileName)
    {
        safeFileName = Uri.UnescapeDataString(fileName);
        if (string.IsNullOrWhiteSpace(safeFileName) ||
            safeFileName.Contains('/') ||
            safeFileName.Contains('\\') ||
            Path.GetFileName(safeFileName) != safeFileName ||
            safeFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        return IsEnabledPak(safeFileName) || IsDisabledPak(safeFileName);
    }

    private static bool TryResolvePath(string modDirectory, string fileName, out string path)
    {
        path = "";
        var root = Path.GetFullPath(modDirectory);
        var candidate = Path.GetFullPath(Path.Combine(root, fileName));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        path = candidate;
        return true;
    }

    private static bool IsEnabledPak(string name) =>
        name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase);

    private static bool IsDisabledPak(string name) =>
        name.EndsWith($".pak{DisabledSuffix}", StringComparison.OrdinalIgnoreCase);

    private static string GetBaseName(string fileName)
    {
        return IsEnabledPak(fileName)
            ? Path.GetFileNameWithoutExtension(fileName)
            : Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(fileName));
    }

    private static string BuildDisplayName(string baseName)
    {
        var cleaned = baseName.Replace('_', ' ').Replace('-', ' ').Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? baseName : cleaned;
    }

    private static bool TryReadNexusModId(string baseName, out int modId)
    {
        modId = 0;
        var match = NexusFileNamePattern().Match(baseName);
        return match.Success && int.TryParse(match.Groups["id"].Value, out modId);
    }

    [GeneratedRegex(@"(?:^|[-_\s])(?<id>\d{1,9})(?:[-_\s]\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NexusFileNamePattern();

    private sealed record ModListResponse(string ModDirectory, IReadOnlyList<ModInfoResponse> Mods);

    private sealed record ModInfoResponse(
        string FileName,
        string DisplayName,
        bool Enabled,
        long SizeBytes,
        DateTime? InstalledUtc,
        IReadOnlyList<string> CompanionFiles,
        int? NexusModId,
        string? NexusUrl);
}
