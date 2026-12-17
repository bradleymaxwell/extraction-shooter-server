using Dapper;
using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Stash;
using Npgsql;

namespace ExtractionShooter.Server.Services.Inbox;

public class InboxRepository
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly DatabaseTransactionFactory _databaseTransactionFactory;

    public InboxRepository(NpgsqlDataSource dataSource, DatabaseTransactionFactory databaseTransactionFactory)
    {
        _dataSource = dataSource;
        _databaseTransactionFactory = databaseTransactionFactory;
    }

    public async Task<IReadOnlyList<Item>> GetItemsAsync(string userId)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        var rows = await connection.QueryAsync<InboxItemRow>(
            """
            SELECT item_instance_id AS ItemInstanceId, item_config_id AS ItemConfigId
            FROM inbox_items
            WHERE user_id = @UserId
            """,
            new { UserId = userId });
        return rows.Select(r => new Item { InstanceId = r.ItemInstanceId, ConfigId = r.ItemConfigId }).ToList();
    }

    /// <summary>
    /// Returns the user's inbox items and locks them until the transaction ends, so a second claim for the same user
    /// waits here until the first one has finished.
    /// </summary>
    public static async Task<List<Item>> GetAndLockItemsAsync(string userId, DatabaseTransaction transaction)
    {
        var rows = await transaction.Connection.QueryAsync<InboxItemRow>(
            """
            SELECT item_instance_id AS ItemInstanceId, item_config_id AS ItemConfigId
            FROM inbox_items
            WHERE user_id = @UserId
            FOR UPDATE
            """,
            new { UserId = userId },
            transaction.NpgsqlTransaction);
        return rows.Select(r => new Item { InstanceId = r.ItemInstanceId, ConfigId = r.ItemConfigId }).ToList();
    }

    public static async Task RemoveItemsAsync(IEnumerable<Guid> itemInstanceIds, DatabaseTransaction transaction)
    {
        await transaction.Connection.ExecuteAsync(
            "DELETE FROM inbox_items WHERE item_instance_id = ANY(@ItemInstanceIds)",
            new { ItemInstanceIds = itemInstanceIds.ToArray() },
            transaction.NpgsqlTransaction);
    }

    /// <summary>
    /// Adds the items to each user's inbox, all or nothing: in the given transaction, or one of its own if none is
    /// given.
    /// </summary>
    public async Task AddItemsAsync(IReadOnlyDictionary<string, List<Item>> itemsByUserId, DatabaseTransaction? transaction = null)
    {
        if (transaction is not null)
        {
            await AddItemsInTransactionAsync(itemsByUserId, transaction);
            return;
        }

        await using var ownTransaction = await _databaseTransactionFactory.BeginAsync();
        await AddItemsInTransactionAsync(itemsByUserId, ownTransaction);
        await ownTransaction.CommitAsync();
    }

    private static async Task AddItemsInTransactionAsync(IReadOnlyDictionary<string, List<Item>> itemsByUserId, DatabaseTransaction transaction)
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

        // Dapper runs the insert once per row.
        await transaction.Connection.ExecuteAsync(
            """
            INSERT INTO inbox_items (item_instance_id, user_id, item_config_id)
            VALUES (@ItemInstanceId, @UserId, @ItemConfigId)
            """,
            rows,
            transaction.NpgsqlTransaction);
    }

    private class InboxItemRow
    {
        public Guid ItemInstanceId { get; init; }
        public string ItemConfigId { get; init; } = "";
    }
}
