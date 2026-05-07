namespace WRSM.Server.WindrosePlus;

public interface IWindrosePlusClient
{
    Task<WindrosePlusHealth> GetHealthAsync(CancellationToken cancellationToken = default);
    Task<WindroseStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<RconResult> SendRconAsync(string command, CancellationToken cancellationToken = default);
    Task<RconResult> SendRconAsync(string command, IReadOnlyList<string> args, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WindroseCommand>> GetCommandsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WindroseRconLogEntry>> GetRconLogAsync(CancellationToken cancellationToken = default);
    Task<WindrosePakStatus> GetPakStatusAsync(CancellationToken cancellationToken = default);
    Task<WindroseMapInfo> GetMapInfoAsync(CancellationToken cancellationToken = default);
    Task<WindroseLiveMap> GetLiveMapAsync(CancellationToken cancellationToken = default);
    Task<WindroseMapTile?> GetMapTileAsync(int zoom, int x, int y, CancellationToken cancellationToken = default);
    Task<WindroseConfigSnapshot> GetConfigAsync(CancellationToken cancellationToken = default);
}
