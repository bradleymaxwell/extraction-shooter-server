using ExtractionShooter.Server.Services.Sqs;

namespace ExtractionShooter.Server.Services.Matches;

public class MatchService
{
    public const string MapId = "summoners_rift";
    private const int MinPlayersPerMatch = 6;
    private const int MaxPlayersPerMatch = 12;
    private const int BaseLoadoutScoreSpreadTolerance = 150;
    private const int ExtendedLoadoutScoreSpreadTolerance = 350;
    private readonly MatchRepository _matchRepository;
    private readonly SqsService _sqsService;

    public MatchService(MatchRepository matchRepository, SqsService sqsService)
    {
        _matchRepository = matchRepository;
        _sqsService = sqsService;
    }
    
    public async Task QueueAsync(HashSet<string> userIds, string mapId)
    {
        // TODO: get the userIds from a server group rather than relying on client saying what users are in a group
        // lock the queue attempt so groups cant be concurrently added
        // validate that none of the users are queue locked
        var loadouts = await _matchRepository.GetLoadoutsAsync(userIds);
        var loadoutScore = loadouts.Sum(l => l.EquippedItemIdsBySlotType.Values.Sum(GetItemScore));
        var ticket = new MatchQueueTicket(Guid.NewGuid(), userIds, mapId, DateTime.UtcNow, loadoutScore);
        await _matchRepository.AddTicketToQueueAsync(ticket);
        // TODO: add ticket to redis queue and lock players from queuing again
    }

    public async Task ProcessLongestQueuedTicketsAsync(int batchSize, CancellationToken stoppingToken)
    {
        var ticketsBatch = (await _matchRepository.GetOldestTicketsFromQueueAsync(MapId, batchSize)).ToList();
        if (ticketsBatch.Count == 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            return;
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
            var candidates = await _matchRepository.GetTicketsWithinLoadoutScoreRangeAsync(
                MapId,
                ticket.LoadoutScore - tolerance,
                ticket.LoadoutScore + tolerance,
                limit);

            var currentMatchedTickets = new List<MatchQueueTicket> { ticket };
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
                var potentialMatch = currentMatchedTickets.Append(candidate);
                var allTolerate = potentialMatch.All(t => GetSpreadTolerance(t, now) >= spread);
                if (allTolerate)
                {
                    currentMatchedTickets.Add(candidate);
                    playerCount += candidate.UserIds.Count;
                    minScore = newMin;
                    maxScore = newMax;
                }

                if (playerCount == MaxPlayersPerMatch)
                {
                    break;
                }
            }

            if (playerCount < MinPlayersPerMatch)
            {
                continue;
            }

            // Publish before removing tickets: if publishing fails the tickets stay queued and get retried next tick.
            var message = new CreateMatchMessage(
                Guid.NewGuid(),
                MapId,
                currentMatchedTickets.Select(t => new CreateMatchMessage.Team(t.Id, t.UserIds)).ToList(),
                now);
            await _sqsService.SendMessageAsync(message, stoppingToken);

            foreach (var matchedTicket in currentMatchedTickets)
            {
                matchedTickets.Add(matchedTicket.Id);
                await _matchRepository.RemoveTicketFromQueueAsync(matchedTicket);
            }
        }
    }

    private int GetItemScore(string itemId)
    {
        // TODO: get the item config then return the value
        return 1;
    }
    
    private static int GetSpreadTolerance(MatchQueueTicket ticket, DateTime now)
    {
        return (now - ticket.JoinedAt).TotalSeconds <= 10
            ? BaseLoadoutScoreSpreadTolerance
            : ExtendedLoadoutScoreSpreadTolerance;
    }
}