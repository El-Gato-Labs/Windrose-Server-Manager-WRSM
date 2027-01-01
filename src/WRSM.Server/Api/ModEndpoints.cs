using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using WRSM.Server.Audit;
using WRSM.Server.Backups;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static partial class ModEndpoints
{
    private const string ModsRelativeDirectory = @"R5\Content\Paks\~mods";
    private const string StagingRelativeDirectory = ".wrsm-staging";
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
            IServerProcessManager processes,
            ServerOperationStore operations,
            RestoreRecoveryService recovery,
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

            if (ServerIdentityGuard.TryRead(http, out var expectedServerId) is { } badServerId)
            {
                return badServerId;
            }

            if (!TryReadEnabled(request, out var enabled, out var error))
            {
                return Results.BadRequest(new { error });
            }

            if (!TryValidateModFileName(fileName, out var safeFileName))
            {
                return Results.BadRequest(new { error = "Mod file name must be a .pak or .pak.disabled file in the mods directory." });
            }

            // The slot is held until the files are renamed, so the game cannot be started halfway through a toggle.
            using var lease = await ConfigWriteGuard.AcquireAsync(
                processes,
                operations,
                recovery,
                "Stop the server before enabling or disabling mods.",
                session.UserName,
                ct,
                () => expectedServerId is null || ActiveServerIdentity.Matches(config, expectedServerId));
            if (lease.Refusal is not null)
            {
                return lease.Refusal;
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

            // A mod is a .pak plus companion files; it is either fully toggled or left exactly as it was. Every
            // target is checked before the first rename, so a companion that is in the way is reported instead of
            // being skipped, which would leave the mod half toggled while the request reports success.
            var companions = PlanCompanionMoves(modDirectory, baseName, enabled, out var occupiedTarget);
            if (occupiedTarget is not null)
            {
                var occupied = $"Mod state could not be changed because {occupiedTarget} already exists.";
                lease.Fail(occupied);
                return Results.Conflict(new { error = occupied });
            }

            var moved = new List<(string From, string To)>();
            try
            {
                MoveTracked(sourcePath, targetPath, moved);
                foreach (var (from, to) in companions)
                {
                    MoveTracked(from, to, moved);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var unrestored = RollBack(moved);
                var message = ex is UnauthorizedAccessException
                    ? "WRSM does not have permission to change this mod."
                    : "Mod state could not be changed because a target file already exists or is locked.";
                if (unrestored.Count > 0)
                {
                    message += $" Some files could not be put back; rename them by hand: {string.Join("; ", unrestored)}.";
                    lease.Fail(message);
                    return Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                lease.Fail(message);
                return ex is UnauthorizedAccessException
                    ? Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable)
                    : Results.Conflict(new { error = message });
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

        // The body is the file itself, not a form, so a large mod is streamed to disk instead of being buffered.
        app.MapPost("/api/v1/mods", async (
            HttpContext http,
            string? fileName,
            bool? overwrite,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            AuditLog audit,
            IServerProcessManager processes,
            ServerOperationStore operations,
            RestoreRecoveryService recovery,
            CancellationToken ct) =>
        {
            // Raised before anything can refuse the request: a body over the default limit would otherwise cut the
            // connection and the browser would report a network error instead of the reason.
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            {
                bodySize.MaxRequestBodySize = ModPackage.MaxUploadBytes;
            }

            if (AuthGuards.RequireWrite(http, config, sessions, csrf, out var session) is { } refusal)
            {
                return refusal;
            }

            if (ServerIdentityGuard.TryRead(http, out var expectedServerId) is { } badServerId)
            {
                return badServerId;
            }

            var uploadName = (fileName ?? "").Trim();
            if (!ModPackage.IsSafeFileName(uploadName) || !ModPackage.IsSupportedUpload(uploadName))
            {
                return Results.BadRequest(new { error = "Choose a .pak or .zip file." });
            }

            if (http.Request.ContentLength > ModPackage.MaxUploadBytes)
            {
                return Results.Json(new { error = "The file is larger than 2 GB." }, statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            using var lease = await ConfigWriteGuard.AcquireAsync(
                processes,
                operations,
                recovery,
                "Stop the server before installing mods.",
                session.UserName,
                ct,
                () => expectedServerId is null || ActiveServerIdentity.Matches(config, expectedServerId));
            if (lease.Refusal is not null)
            {
                return lease.Refusal;
            }

            var gameDirectory = config.Operations.GameDirectory;
            if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(Path.Combine(gameDirectory, "R5", "Content")))
            {
                lease.Fail("The game server is not installed.");
                return Results.Conflict(new { error = "The game server is not installed." });
            }

            // Staged on the same drive as the mods, so putting a mod in place is a rename, and outside Content\Paks, where
            // the game would load a half-written file.
            var staging = Path.Combine(gameDirectory, StagingRelativeDirectory, Guid.NewGuid().ToString("N"));
            var discardStaging = true;
            try
            {
                var incoming = Path.Combine(staging, "incoming");
                Directory.CreateDirectory(incoming);
                var uploadPath = Path.Combine(staging, "upload");
                await using (var target = new FileStream(uploadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await http.Request.Body.CopyToAsync(target, ct);
                }

                var files = await ModPackage.UnpackAsync(uploadPath, uploadName, incoming, ct);
                var modDirectory = GetModDirectory(config);
                Directory.CreateDirectory(modDirectory);
                var baseNames = files.Select(GetAnyBaseName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var installed = baseNames.Where(name => ExistingModFiles(modDirectory, name).Count > 0).ToArray();
                if (installed.Length > 0 && overwrite != true)
                {
                    var message = $"Already installed: {string.Join(", ", installed)}.";
                    lease.Fail(message);
                    return Results.Conflict(new { error = message, existing = installed });
                }

                ReplaceMods(modDirectory, incoming, Path.Combine(staging, "replaced"), files, installed);
                await audit.AppendAsync(
                    new AuditEntry(
                        DateTimeOffset.UtcNow,
                        session.UserName,
                        "mods.install",
                        uploadName,
                        true,
                        (installed.Length > 0 ? "replaced " : "installed ") + string.Join(", ", baseNames),
                        0),
                    CancellationToken.None);
                return Results.Ok(new ModListResponse(modDirectory, ListMods(modDirectory)));
            }
            catch (InvalidDataException ex)
            {
                lease.Fail(ex.Message);
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (BadHttpRequestException ex)
            {
                lease.Fail("The upload was not completed.");
                return Results.Json(new { error = "The upload was not completed." }, statusCode: ex.StatusCode);
            }
            catch (OperationCanceledException)
            {
                lease.Fail("The upload was cancelled.");
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                discardStaging = ex is not ModRollbackException;
                var message = "The mod could not be installed: " + LogResponseSanitizer.SanitizeText(ex.Message);
                lease.Fail(message);
                return Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            finally
            {
                if (discardStaging)
                {
                    TryDeleteStaging(staging);
                }
            }
        });

        app.MapDelete("/api/v1/mods/{fileName}", async (
            HttpContext http,
            string fileName,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            AuditLog audit,
            IServerProcessManager processes,
            ServerOperationStore operations,
            RestoreRecoveryService recovery,
            CancellationToken ct) =>
        {
            if (AuthGuards.RequireWrite(http, config, sessions, csrf, out var session) is { } refusal)
            {
                return refusal;
            }

            if (ServerIdentityGuard.TryRead(http, out var expectedServerId) is { } badServerId)
            {
                return badServerId;
            }

            if (!TryValidateModFileName(fileName, out var safeFileName))
            {
                return Results.BadRequest(new { error = "Mod file name must be a .pak or .pak.disabled file in the mods directory." });
            }

            using var lease = await ConfigWriteGuard.AcquireAsync(
                processes,
                operations,
                recovery,
                "Stop the server before removing mods.",
                session.UserName,
                ct,
                () => expectedServerId is null || ActiveServerIdentity.Matches(config, expectedServerId));
            if (lease.Refusal is not null)
            {
                return lease.Refusal;
            }

            var modDirectory = GetModDirectory(config);
            if (!Directory.Exists(modDirectory) ||
                !TryResolvePath(modDirectory, safeFileName, out var path) ||
                !File.Exists(path))
            {
                lease.Fail("Mod file was not found.");
                return Results.NotFound(new { error = "Mod file was not found." });
            }

            // Moved out first and deleted after: a locked file leaves the whole mod where it was.
            var staging = Path.Combine(config.Operations.GameDirectory, StagingRelativeDirectory, Guid.NewGuid().ToString("N"));
            var discardStaging = true;
            try
            {
                Directory.CreateDirectory(staging);
                var names = FindCompanionFiles(modDirectory, GetBaseName(safeFileName), IsEnabledPak(safeFileName)).Prepend(safeFileName);
                MoveAll(names.Select(name => (Path.Combine(modDirectory, name), Path.Combine(staging, name))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                discardStaging = ex is not ModRollbackException;
                var message = "The mod could not be removed: " + LogResponseSanitizer.SanitizeText(ex.Message);
                lease.Fail(message);
                return Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            finally
            {
                if (discardStaging)
                {
                    TryDeleteStaging(staging);
                }
            }

            await audit.AppendAsync(
                new AuditEntry(DateTimeOffset.UtcNow, session.UserName, "mods.remove", safeFileName, true, "removed", 0),
                CancellationToken.None);
            return Results.Ok(new ModListResponse(modDirectory, ListMods(modDirectory)));
        });
    }

    // Takes the files of the mods being replaced out and puts the new ones in, or changes nothing. A mod that was disabled
    // stays disabled.
    private static void ReplaceMods(
        string modDirectory,
        string incoming,
        string replaced,
        IReadOnlyList<string> files,
        IReadOnlyList<string> installed)
    {
        Directory.CreateDirectory(replaced);
        var keepDisabled = installed
            .Where(name => !File.Exists(Path.Combine(modDirectory, name + ".pak")))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moves = installed
            .SelectMany(name => ExistingModFiles(modDirectory, name))
            .Select(name => (Path.Combine(modDirectory, name), Path.Combine(replaced, name)))
            .Concat(files.Select(name => (
                Path.Combine(incoming, name),
                Path.Combine(modDirectory, keepDisabled.Contains(GetAnyBaseName(name)) ? name + DisabledSuffix : name))));
        MoveAll(moves.ToArray());
    }

    private static void MoveAll(IEnumerable<(string From, string To)> moves)
    {
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (var (from, to) in moves)
            {
                MoveTracked(from, to, moved);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var unrestored = RollBack(moved);
            if (unrestored.Count == 0)
            {
                throw;
            }

            throw new ModRollbackException(
                $"{ex.Message} Some files could not be put back and were left in {StagingRelativeDirectory}: {string.Join("; ", unrestored)}.",
                ex);
        }
    }

    // A leftover only costs disk space, so failing to delete it does not fail a change that already went through.
    private static void TryDeleteStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            var parent = Path.GetDirectoryName(staging)!;
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static IReadOnlyList<string> ExistingModFiles(string modDirectory, string baseName)
    {
        return CompanionExtensions.Prepend(".pak")
            .SelectMany(extension => new[] { baseName + extension, baseName + extension + DisabledSuffix })
            .Where(name => File.Exists(Path.Combine(modDirectory, name)))
            .ToArray();
    }

    private static string GetAnyBaseName(string fileName) => Path.GetFileNameWithoutExtension(fileName);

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

    private static void MoveTracked(string from, string to, List<(string From, string To)> moved)
    {
        File.Move(from, to);
        moved.Add((from, to));
    }

    // Undoes the renames already made, newest first. Returns what could not be put back.
    private static List<string> RollBack(List<(string From, string To)> moved)
    {
        var unrestored = new List<string>();
        for (var index = moved.Count - 1; index >= 0; index--)
        {
            var (from, to) = moved[index];
            try
            {
                File.Move(to, from);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unrestored.Add($"{Path.GetFileName(to)} back to {Path.GetFileName(from)}");
            }
        }

        return unrestored;
    }

    // The renames that toggle the companion files that exist. occupiedTarget names the first target that already exists,
    // in which case nothing may be renamed.
    private static List<(string From, string To)> PlanCompanionMoves(
        string modDirectory,
        string baseName,
        bool enabled,
        out string? occupiedTarget)
    {
        occupiedTarget = null;
        var planned = new List<(string From, string To)>();
        foreach (var extension in CompanionExtensions)
        {
            var sourceName = enabled
                ? $"{baseName}{extension}{DisabledSuffix}"
                : $"{baseName}{extension}";
            var targetName = enabled
                ? $"{baseName}{extension}"
                : $"{baseName}{extension}{DisabledSuffix}";

            var sourcePath = Path.Combine(modDirectory, sourceName);
            if (!File.Exists(sourcePath))
            {
                continue;
            }

            var targetPath = Path.Combine(modDirectory, targetName);
            if (File.Exists(targetPath))
            {
                occupiedTarget ??= targetName;
                continue;
            }

            planned.Add((sourcePath, targetPath));
        }

        return planned;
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

    // The files of a failed change could not all be put back, so the staging folder still holds some of them.
    private sealed class ModRollbackException(string message, Exception inner) : IOException(message, inner);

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
