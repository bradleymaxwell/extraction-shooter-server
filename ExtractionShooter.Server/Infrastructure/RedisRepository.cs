using StackExchange.Redis;

namespace ExtractionShooter.Server.Infrastructure;

public class RedisRepository
{
    private readonly IDatabase _database;

    public RedisRepository(IConnectionMultiplexer connectionMultiplexer)
    {
        _database = connectionMultiplexer.GetDatabase();
    }

    public async Task AddToSortedSetAsync(string key, string value, double score)
    {
        await _database.SortedSetAddAsync(key, value, score);
    }

    public async Task<IEnumerable<string>> GetSortedSetAsync(string key, long start = 0, long stop = -1)
    {
        var values = await _database.SortedSetRangeByRankAsync(key, start, stop);
        return values.Select(v => v.ToString());
    }

    public async Task<IEnumerable<string>> GetSortedSetByScoreAsync(string key, double min, double max, long take = 100)
    {
        var values = await _database.SortedSetRangeByScoreAsync(key, min, max, Exclude.None, Order.Ascending, 0, take);
        return values.Select(v => v.ToString());
    }

    public async Task RemoveFromSortedSetAsync(string key, string value)
    {
        await _database.SortedSetRemoveAsync(key, value);
    }

    public async Task HashSetAsync(string key, string field, string value)
    {
        await _database.HashSetAsync(key, field, value);
    }

    public async Task<string?> HashGetAsync(string key, string field)
    {
        var value = await _database.HashGetAsync(key, field);
        return value.HasValue ? value.ToString() : null;
    }

    public async Task<IEnumerable<string>> HashGetBatchAsync(string key, IEnumerable<string> fields)
    {
        var redisFields = fields.Select(f => (RedisValue)f).ToArray();
        var values = await _database.HashGetAsync(key, redisFields);
        return values.Where(v => v.HasValue).Select(v => v.ToString());
    }

    public async Task HashDeleteAsync(string key, string field)
    {
        await _database.HashDeleteAsync(key, field);
    }
}