using ExtractionShooter.Server.Services.Matches;

namespace ExtractionShooter.Server.GameHost.Matches;

public class MatchHost
{
    private readonly ILogger<MatchHost> _logger;

    public MatchHost(ILogger<MatchHost> logger)
    {
        _logger = logger;
    }

    public async Task RunMatchSimulationAsync(CreateMatchMessage message)
    {
        _logger.LogInformation("Match {MatchId} started", message.MatchId);
        try
        {
            // TODO: replace with the real match simulation.
            await Task.Delay(TimeSpan.FromSeconds(30));
            _logger.LogInformation("Match {MatchId} finished", message.MatchId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Match {MatchId} crashed", message.MatchId);
        }
    }
}
