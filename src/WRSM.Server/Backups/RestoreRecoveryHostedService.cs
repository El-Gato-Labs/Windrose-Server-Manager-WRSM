using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace WRSM.Server.Backups;

// Repairs an interrupted restore once at startup. It must be registered before every service that can start the
// game (auto-start, watchdog), because hosted services start in registration order and a game started over a
// missing SaveProfiles folder generates a brand new world.
public sealed class RestoreRecoveryHostedService : IHostedService
{
    private readonly ManualBackupService _backups;
    private readonly ILogger<RestoreRecoveryHostedService> _logger;

    public RestoreRecoveryHostedService(ManualBackupService backups, ILogger<RestoreRecoveryHostedService> logger)
    {
        _backups = backups;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var status = await _backups.RecoverInterruptedRestoreAsync(cancellationToken);
            if (status.Notice is not null)
            {
                _logger.LogWarning("Interrupted restore check: {Notice}", status.Notice);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // WRSM must still start so the admin can see the problem; the notice is also served by GET /api/v1/backups.
            _logger.LogError(ex, "Checking for an interrupted restore failed.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
