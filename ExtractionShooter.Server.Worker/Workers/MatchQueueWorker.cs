using ExtractionShooter.Server.Services.Matches;

namespace ExtractionShooter.Server.Worker.Workers;

public class MatchQueueWorker : BackgroundService
{
    private readonly MatchService _matchService;
    private readonly ILogger<MatchQueueWorker> _logger;

    public MatchQueueWorker(MatchService matchService, ILogger<MatchQueueWorker> logger)
    {
        _matchService = matchService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("MatchQueueWorker starting.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _matchService.ProcessLongestQueuedTicketsAsync(50, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while processing match queue");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}