using Dapper;
using ExtractionShooter.Server.Services.Stash;
using Npgsql;

namespace ExtractionShooter.Server.Services.Inbox;

public class InboxRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public InboxRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    /// <summary>Adds the items to each user's inbox, all or nothing.</summary>
    public async Task AddItemsAsync(IReadOnlyDictionary<string, List<Item>> itemsByUserId)
    {
        var rows = itemsByUserId
            .SelectMany(entry => entry.Value.Select(item => new
            {
                UserId = entry.Key,
                ItemInstanceId = item.InstanceId,
                ItemConfigId = item.ConfigId
            }))
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Dapper runs the insert once per row.
        await connection.ExecuteAsync(
            """
            INSERT INTO inbox_items (item_instance_id, user_id, item_config_id)
            VALUES (@ItemInstanceId, @UserId, @ItemConfigId)
            """,
            rows,
            transaction);

        await transaction.CommitAsync();
    }
}
