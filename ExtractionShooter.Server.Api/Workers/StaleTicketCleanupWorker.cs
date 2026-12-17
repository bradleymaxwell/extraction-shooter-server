using ExtractionShooter.Server.Services.Matches;

namespace ExtractionShooter.Server.Api.Workers;

/// <summary>
/// Housekeeping, separate from the match queue tick: deletes matched tickets whose GameHost never cleaned them up,
/// so those players can queue again. Runs on every API instance without a lock.
/// </summary>
public class StaleTicketCleanupWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly MatchService _matchService;
    private readonly ILogger<StaleTicketCleanupWorker> _logger;

    public StaleTicketCleanupWorker(MatchService matchService, ILogger<StaleTicketCleanupWorker> logger)
    {
        _matchService = matchService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("StaleTicketCleanupWorker starting.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var deleted = await _matchService.DeleteStaleMatchedTicketsAsync();
                if (deleted > 0)
                {
                    _logger.LogWarning("Deleted {Count} stale matched tickets; a GameHost didn't clean up after its match", deleted);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while deleting stale matched tickets");
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }
}
