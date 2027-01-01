using WRSM.Server.Api;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

// Whether WindrosePlus can show a message to everyone in the game. Command is the first candidate the live
// command catalog contains; CatalogRead is false when the catalog itself could not be read, so "unknown" is never
// reported as "WindrosePlus has no such command".
public sealed record BroadcastCapability(string? Command, bool CatalogRead, string Reason)
{
    public bool Available => Command is not null;
}

public interface IWindrosePlusCommandCatalog
{
    // The commands WindrosePlus offers: its command file first, which needs no answer from the game, then the commands
    // endpoint, then wp.help. CatalogRead is false when none of them gave a usable list.
    Task<WindroseCommandCatalogRead> ReadCommandsAsync(CancellationToken cancellationToken);

    // The in-game message command, from a catalog read that is cached briefly.
    Task<BroadcastCapability> GetBroadcastAsync(CancellationToken cancellationToken);
}

// FailureReason says why no command list could be produced; it is set whenever CatalogRead is false, because a list
// that is empty or unparseable is indistinguishable from a dashboard that answered badly.
public sealed record WindroseCommandCatalogRead(
    IReadOnlyList<WindroseCommand> Commands,
    bool CatalogRead,
    string? FailureReason = null);

// Single owner of "which commands does the installed WindrosePlus offer", shared by the console command list and the
// capability checks that depend on a specific command being there.
public sealed class WindrosePlusCommandCatalog : IWindrosePlusCommandCatalog
{
    // Candidate in-game message commands in order of preference. No released WindrosePlus (through 1.3.17) has one;
    // this is the only place that names them.
    public static readonly IReadOnlyList<string> BroadcastCommandCandidates = ["wp.say", "wp.broadcast", "wp.announce"];

    public const string NoBroadcastMessage =
        "WindrosePlus has no in-game message command, so players cannot be warned in game.";

    public const string CommandListUnavailablePrefix = "WindrosePlus did not return its command list: ";

    public const string CatalogUnreadableMessage =
        "WindrosePlus did not report its commands, so in-game messages cannot be confirmed.";

    private static readonly TimeSpan CatalogTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UnreadableTtl = TimeSpan.FromSeconds(10);

    private readonly WrsmConfig _config;
    private readonly IWindrosePlusClient _windrose;
    private readonly TimeProvider _time;
    private readonly IWindrosePlusDataFiles? _dataFiles;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _cacheGate = new();

    private BroadcastCapability? _cached;
    private DateTimeOffset _cachedUntil;

    public WindrosePlusCommandCatalog(
        WrsmConfig config,
        IWindrosePlusClient windrose,
        TimeProvider? timeProvider = null,
        IWindrosePlusDataFiles? dataFiles = null)
    {
        _config = config;
        _windrose = windrose;
        _time = timeProvider ?? TimeProvider.System;
        _dataFiles = dataFiles;
    }

    public async Task<WindroseCommandCatalogRead> ReadCommandsAsync(CancellationToken cancellationToken)
    {
        var fromFile = FilterWindrosePlusCommands(_dataFiles?.ReadCommands() ?? Array.Empty<WindroseCommand>());
        if (fromFile.Count > 0)
        {
            return new WindroseCommandCatalogRead(fromFile, true);
        }

        string? endpointFailure = null;
        try
        {
            var commands = await WindrosePlusTimeout.RunAsync(
                _windrose.GetCommandsAsync,
                cancellationToken,
                WindrosePlusTimeout.OptionalReadTimeout(_config));
            var filtered = FilterWindrosePlusCommands(commands);
            if (filtered.Count > 0)
            {
                return new WindroseCommandCatalogRead(filtered, true);
            }
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            endpointFailure = "command list request failed (" + Describe(ex) + ")";
        }

        var help = await ReadCommandsFromHelpAsync(cancellationToken);
        if (help.CatalogRead)
        {
            return help;
        }

        var failure = string.Join("; ", new[] { endpointFailure, help.FailureReason }.Where(static reason => reason is not null));
        return failure.Length == 0 ? help : help with { FailureReason = failure };
    }

    public async Task<BroadcastCapability> GetBroadcastAsync(CancellationToken cancellationToken)
    {
        if (TryGetCached(out var cached))
        {
            return cached;
        }

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            if (TryGetCached(out cached))
            {
                return cached;
            }

            var read = await ReadCommandsAsync(cancellationToken);
            var capability = Evaluate(read);
            lock (_cacheGate)
            {
                _cached = capability;
                _cachedUntil = _time.GetUtcNow() + (read.CatalogRead ? CatalogTtl : UnreadableTtl);
            }

            return capability;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public static BroadcastCapability Evaluate(WindroseCommandCatalogRead read)
    {
        if (!read.CatalogRead)
        {
            return new BroadcastCapability(null, false, CatalogUnreadableMessage);
        }

        foreach (var candidate in BroadcastCommandCandidates)
        {
            var match = read.Commands.FirstOrDefault(command =>
                string.Equals(command.Name, candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return new BroadcastCapability(match.Name, true, match.Name);
            }
        }

        return new BroadcastCapability(null, true, NoBroadcastMessage);
    }

    private bool TryGetCached(out BroadcastCapability cached)
    {
        lock (_cacheGate)
        {
            if (_cached is { } value && _time.GetUtcNow() < _cachedUntil)
            {
                cached = value;
                return true;
            }
        }

        cached = null!;
        return false;
    }

    private async Task<WindroseCommandCatalogRead> ReadCommandsFromHelpAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await WindrosePlusTimeout.RunAsync(
                innerCt => _windrose.SendRconAsync("wp.help", innerCt),
                cancellationToken,
                WindrosePlusTimeout.PageCommandTimeout());
            if (!result.Success)
            {
                return new WindroseCommandCatalogRead(
                    Array.Empty<WindroseCommand>(),
                    false,
                    "wp.help failed (" + (string.IsNullOrWhiteSpace(result.Message) ? "no message" : result.Message.Trim()) + ")");
            }

            var parsed = ParseWindrosePlusHelp(result.Message);
            return parsed.Count > 0
                ? new WindroseCommandCatalogRead(parsed, true)
                : new WindroseCommandCatalogRead(parsed, false, "wp.help output could not be parsed");
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            return new WindroseCommandCatalogRead(
                Array.Empty<WindroseCommand>(),
                false,
                "wp.help failed (" + Describe(ex) + ")");
        }
    }

    private static string Describe(Exception exception)
    {
        return string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message.Trim();
    }

    private static IReadOnlyList<WindroseCommand> FilterWindrosePlusCommands(IReadOnlyList<WindroseCommand> commands)
    {
        return commands
            .Where(command => IsWindrosePlusCommand(command.Name))
            .OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static IReadOnlyList<WindroseCommand> ParseWindrosePlusHelp(string? helpText)
    {
        if (string.IsNullOrWhiteSpace(helpText))
        {
            return Array.Empty<WindroseCommand>();
        }

        var commands = new List<WindroseCommand>();
        var category = "";
        foreach (var rawLine in helpText.Split('\n', StringSplitOptions.TrimEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("[", StringComparison.Ordinal) &&
                line.EndsWith("]", StringComparison.Ordinal) &&
                line.Length > 2)
            {
                category = line[1..^1];
                continue;
            }

            if (!line.StartsWith("wp.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parts = line.Split(" - ", 2, StringSplitOptions.TrimEntries);
            var usage = parts[0];
            var name = usage.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!IsWindrosePlusCommand(name))
            {
                continue;
            }

            commands.Add(new WindroseCommand(
                name!,
                usage,
                parts.Length == 2 ? parts[1] : "",
                category));
        }

        return commands
            .GroupBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    internal static bool IsWindrosePlusCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        return command.TrimStart().StartsWith("wp.", StringComparison.OrdinalIgnoreCase);
    }
}
