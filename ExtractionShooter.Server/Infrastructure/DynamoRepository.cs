using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.DataModel;

namespace ExtractionShooter.Server.Infrastructure;

public class DynamoRepository
{
    private readonly DynamoDBContext _context;

    public DynamoRepository(IAmazonDynamoDB client)
    {
        _context = new DynamoDBContextBuilder()
            .WithDynamoDBClient(() => client)
            .Build();
    }

    public async Task SaveAsync<T>(
        T document,
        CancellationToken cancellationToken = default)
        where T : class
    {
        await _context.SaveAsync(document, cancellationToken);
    }
    
    public async Task<T?> MutateAsync<T>(
        object hashKey,
        Action<T> mutate,
        CancellationToken cancellationToken = default)
        where T : class
    {
        var document = await _context.LoadAsync<T>(hashKey, cancellationToken);
        if (document is null)
        {
            return null;
        }

        mutate(document);
        await _context.SaveAsync(document, cancellationToken);
        return document;
    }

    public async Task<T?> MutateAsync<T>(
        object hashKey,
        object rangeKey,
        Action<T> mutate,
        CancellationToken cancellationToken = default)
        where T : class
    {
        var document = await _context.LoadAsync<T>(hashKey, rangeKey, cancellationToken);
        if (document is null)
        {
            return null;
        }

        mutate(document);
        await _context.SaveAsync(document, cancellationToken);
        return document;
    }
    
    public async Task<T?> GetAsync<T>(
        object hashKey,
        object rangeKey,
        CancellationToken cancellationToken = default)
        where T : class
    {
        return await _context.LoadAsync<T>(hashKey, rangeKey, cancellationToken);
    }
    
    public async Task<IList<T>> BatchGetAsync<T>(
        IEnumerable<object> hashKeys,
        CancellationToken cancellationToken = default)
        where T : class
    {
        var batch = _context.CreateBatchGet<T>();
        foreach (var hashKey in hashKeys)
        {
            batch.AddKey(hashKey);
        }

        await batch.ExecuteAsync(cancellationToken);
        return batch.Results;
    }
}