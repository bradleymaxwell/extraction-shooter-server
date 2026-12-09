using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Stash;
using Newtonsoft.Json;

namespace ExtractionShooter.Server.Services.Matches;

public class MatchRepository
{
    private static string GetTicketsHashKey(string mapId) => $"match_tickets:{mapId}";
    private static string GetTimeSortedSetKey(string mapId) => $"match_queue:time:{mapId}";
    private static string GetScoreSortedSetKey(string mapId) => $"match_queue:score:{mapId}";
    private readonly DynamoRepository _dynamoRepository;
    private readonly RedisRepository _redisRepository;
    
    public MatchRepository(DynamoRepository dynamoRepository, RedisRepository redisRepository)
    {
        _dynamoRepository = dynamoRepository;
        _redisRepository = redisRepository;
    }

    public async Task<IList<LoadoutDocument>> GetLoadoutsAsync(HashSet<string> userIds)
    {
        return await _dynamoRepository.BatchGetAsync<LoadoutDocument>(userIds);
    }
    
    public async Task AddTicketToQueueAsync(MatchQueueTicket ticket)
    {
        var ticketJson = JsonConvert.SerializeObject(ticket);
        var id = ticket.Id.ToString();
        await _redisRepository.HashSetAsync(GetTicketsHashKey(ticket.MapId), id, ticketJson);
        await _redisRepository.AddToSortedSetAsync(GetTimeSortedSetKey(ticket.MapId), id, ticket.JoinedAt.Ticks);
        await _redisRepository.AddToSortedSetAsync(GetScoreSortedSetKey(ticket.MapId), id, ticket.LoadoutScore);
    }

    public async Task<IEnumerable<MatchQueueTicket>> GetOldestTicketsFromQueueAsync(string mapId, int amount)
    {
        var ticketIds = await _redisRepository.GetSortedSetAsync(GetTimeSortedSetKey(mapId), 0, amount - 1);
        var idsList = ticketIds.ToList();
        if (idsList.Count == 0)
        {
            return [];
        }

        var ticketJsons = await _redisRepository.HashGetBatchAsync(GetTicketsHashKey(mapId), idsList);
        return ticketJsons.Select(JsonConvert.DeserializeObject<MatchQueueTicket>)!;
    }

    public async Task<IEnumerable<MatchQueueTicket>> GetTicketsWithinLoadoutScoreRangeAsync(string mapId, double minScore, double maxScore, int limit)
    {
        var ticketIds = await _redisRepository.GetSortedSetByScoreAsync(GetScoreSortedSetKey(mapId), minScore, maxScore, limit);
        var idsList = ticketIds.ToList();
        if (idsList.Count == 0)
        {
            return [];
        }

        var ticketJsons = await _redisRepository.HashGetBatchAsync(GetTicketsHashKey(mapId), idsList);
        return ticketJsons.Select(JsonConvert.DeserializeObject<MatchQueueTicket>)!;
    }

    public async Task RemoveTicketFromQueueAsync(MatchQueueTicket ticket)
    {
        var id = ticket.Id.ToString();
        await _redisRepository.RemoveFromSortedSetAsync(GetTimeSortedSetKey(ticket.MapId), id);
        await _redisRepository.RemoveFromSortedSetAsync(GetScoreSortedSetKey(ticket.MapId), id);
        await _redisRepository.HashDeleteAsync(GetTicketsHashKey(ticket.MapId), id);
    }
}