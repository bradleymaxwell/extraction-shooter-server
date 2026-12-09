namespace ExtractionShooter.Server.Services.Matches;

public class MatchService
{
    private readonly MatchRepository _matchRepository;

    public MatchService(MatchRepository matchRepository)
    {
        _matchRepository = matchRepository;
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

    public async Task<IEnumerable<MatchQueueTicket>> GetOldestTicketsFromQueueAsync(string mapId, int amount)
    {
        return await _matchRepository.GetOldestTicketsFromQueueAsync(mapId, amount);
    }

    public async Task<IEnumerable<MatchQueueTicket>> GetTicketsWithinLoadoutScoreRangeAsync(string mapId, double minScore, double maxScore, int limit)
    {
        return await _matchRepository.GetTicketsWithinLoadoutScoreRangeAsync(mapId, minScore, maxScore, limit);
    }

    public async Task RemoveTicketFromQueueAsync(MatchQueueTicket ticket)
    {
        await _matchRepository.RemoveTicketFromQueueAsync(ticket);
    }

    private int GetItemScore(string itemId)
    {
        // TODO: get the item config then return the value
        return 1;
    }
}