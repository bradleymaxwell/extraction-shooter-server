using ExtractionShooter.Server.Services.Matches;

namespace ExtractionShooter.Server.Api.Workers;

public class MatchQueueWorker : BackgroundService
{
    // The most queued tickets matched per tick: the number of queued parties we intend to support.
    private const int MaxTicketsPerTick = 10_000;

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
                await _matchService.ProcessTicketsAsync(MaxTicketsPerTick, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while processing match queue");
            }

            await Task.Delay(TimeSpan.FromSeconds(0.5), stoppingToken);
        }
    }
}