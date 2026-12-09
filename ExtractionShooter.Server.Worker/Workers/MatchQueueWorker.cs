using ExtractionShooter.Server.Services.Matches;

namespace ExtractionShooter.Server.Worker.Workers;

public class MatchQueueWorker : BackgroundService
{
    private const int MinPlayersPerMatch = 6;
    private const int MaxPlayersPerMatch = 12;
    private const int BaseLoadoutScoreSpreadTolerance = 150;
    private const int ExtendedLoadoutScoreSpreadTolerance = 150;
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
                const string mapId = "default-map";
                const int batchSize = 50;
                var ticketsBatch = (await _matchService.GetOldestTicketsFromQueueAsync(mapId, batchSize)).ToList();
                if (ticketsBatch.Count == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    continue;
                }

                var now = DateTime.UtcNow;
                var matchedTickets = new HashSet<Guid>();
                foreach (var ticket in ticketsBatch)
                {
                    if (matchedTickets.Contains(ticket.Id))
                    {
                        continue;
                    }
                    
                    var tolerance = GetSpreadTolerance(ticket, now);
                    var limit = MaxPlayersPerMatch - ticket.UserIds.Count; // limiting to this because minimum team size is 1, so this is the maximum teams that a team can match with
                    var candidates = await _matchService.GetTicketsWithinLoadoutScoreRangeAsync(
                        mapId,
                        ticket.LoadoutScore - tolerance,
                        ticket.LoadoutScore + tolerance,
                        limit);

                    var currentMatch = new List<MatchQueueTicket> { ticket };
                    var playerCount = ticket.UserIds.Count;
                    var minScore = ticket.LoadoutScore;
                    var maxScore = ticket.LoadoutScore;

                    foreach (var candidate in candidates)
                    {
                        if (candidate.Id == ticket.Id)
                        {
                            continue;
                        }
                        
                        if (matchedTickets.Contains(candidate.Id))
                        {
                            continue;
                        }
                        
                        if (playerCount + candidate.UserIds.Count > MaxPlayersPerMatch)
                        {
                            continue;
                        }

                        // Check if candidate can be added based on CURRENT match spread
                        var newMin = Math.Min(minScore, candidate.LoadoutScore);
                        var newMax = Math.Max(maxScore, candidate.LoadoutScore);
                        var spread = newMax - newMin;

                        // All tickets in the potential match (including candidate) must tolerate the NEW spread
                        var potentialMatch = currentMatch.Append(candidate);
                        var allTolerate = potentialMatch.All(t => GetSpreadTolerance(t, now) >= spread);
                        if (allTolerate)
                        {
                            currentMatch.Add(candidate);
                            playerCount += candidate.UserIds.Count;
                            minScore = newMin;
                            maxScore = newMax;
                        }

                        if (playerCount == 12)
                        {
                            break;
                        }
                    }

                    if (playerCount < MinPlayersPerMatch)
                    {
                        continue;
                    }
                    
                    _logger.LogInformation("Match found for map {MapId} with {PlayerCount} players. Score range: {Min}-{Max} (Spread: {Spread})", 
                        mapId, playerCount, minScore, maxScore, maxScore - minScore);
                        
                    foreach (var matchedTicket in currentMatch)
                    {
                        matchedTickets.Add(matchedTicket.Id);
                        await _matchService.RemoveTicketFromQueueAsync(matchedTicket);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred while processing match queue");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    private static int GetSpreadTolerance(MatchQueueTicket ticket, DateTime now)
    {
        return (now - ticket.JoinedAt).TotalSeconds > 10
            ? BaseLoadoutScoreSpreadTolerance
            : ExtendedLoadoutScoreSpreadTolerance;
    }
}