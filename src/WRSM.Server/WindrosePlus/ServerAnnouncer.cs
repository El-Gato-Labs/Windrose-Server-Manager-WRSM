using System.Diagnostics;
using WRSM.Server.Audit;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

// Broadcasts a message to everyone in the game through the in-game message command the installed WindrosePlus
// actually offers (see WindrosePlusCommandCatalog.BroadcastCommandCandidates) and audits it. When WindrosePlus has no
// such command nothing is sent and the result says so. Shared by the announcements endpoint and the restart
// countdown warnings.
public sealed class ServerAnnouncer
{
    public const int MaxMessageLength = 500;
    public const string AuditAction = "announcements.send";

    private readonly WrsmConfig _config;
    private readonly IWindrosePlusClient _windrose;
    private readonly AuditLog _audit;
    private readonly IWindrosePlusCommandCatalog _catalog;

    public ServerAnnouncer(
        WrsmConfig config,
        IWindrosePlusClient windrose,
        AuditLog audit,
        IWindrosePlusCommandCatalog catalog)
    {
        _config = config;
        _windrose = windrose;
        _audit = audit;
        _catalog = catalog;
    }

    // Whether players can be messaged in game right now, with the reason when they cannot.
    public Task<BroadcastCapability> GetAvailabilityAsync(CancellationToken cancellationToken)
    {
        return _catalog.GetBroadcastAsync(cancellationToken);
    }

    // Line breaks become spaces (an in-game message is one line); the result is trimmed and length-checked.
    public static bool TryNormalize(string? message, out string normalized, out string error)
    {
        normalized = (message ?? "")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        error = "";
        if (string.IsNullOrWhiteSpace(normalized))
        {
            error = "Announcement message is required.";
            return false;
        }

        if (normalized.Length > MaxMessageLength)
        {
            error = $"Announcement message must be {MaxMessageLength} characters or fewer.";
            return false;
        }

        return true;
    }

    // An invalid message is reported as a failed result without contacting WindrosePlus or writing an audit entry.
    public async Task<RconResult> SayAsync(string message, string actor, CancellationToken cancellationToken)
    {
        if (!TryNormalize(message, out var normalized, out var error))
        {
            return new RconResult(false, error);
        }

        var watch = Stopwatch.StartNew();
        RconResult result;
        try
        {
            var broadcast = await _catalog.GetBroadcastAsync(cancellationToken);
            if (broadcast.Command is not { } command)
            {
                result = new RconResult(false, broadcast.Reason);
            }
            else
            {
                result = await WindrosePlusTimeout.RunAsync(
                    innerCt => _windrose.SendRconAsync(command, [normalized], innerCt),
                    cancellationToken,
                    WindrosePlusTimeout.CommandTimeout(_config));
            }
        }
        catch (Exception ex)
        {
            result = new RconResult(false, CreateFailureMessage(ex));
        }
        finally
        {
            watch.Stop();
        }

        await _audit.AppendAsync(
            new AuditEntry(
                DateTimeOffset.UtcNow,
                actor,
                AuditAction,
                "server",
                result.Success,
                result.Message,
                watch.ElapsedMilliseconds),
            cancellationToken);

        return result;
    }

    private static string CreateFailureMessage(Exception exception)
    {
        return string.IsNullOrWhiteSpace(exception.Message)
            ? $"RCON request failed: {exception.GetType().Name}"
            : $"RCON request failed: {exception.Message}";
    }
}
