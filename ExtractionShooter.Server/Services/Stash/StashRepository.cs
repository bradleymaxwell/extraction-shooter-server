using Dapper;
using ExtractionShooter.Server.Infrastructure;
using Npgsql;

namespace ExtractionShooter.Server.Services.Stash;

public class StashRepository
{
    // Slots are numbered 0..StashCapacity-1.
    public const int StashCapacity = 250;

    private const string SelectStashSlots = """
        SELECT user_id AS UserId, slot AS Slot, item_instance_id AS ItemInstanceId,
               item_config_id AS ItemConfigId, is_equipped AS IsEquipped
        FROM stash_slots
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly DatabaseTransactionFactory _databaseTransactionFactory;

    public StashRepository(NpgsqlDataSource dataSource, DatabaseTransactionFactory databaseTransactionFactory)
    {
        _dataSource = dataSource;
        _databaseTransactionFactory = databaseTransactionFactory;
    }

    public async Task<IReadOnlyList<StashSlot>> GetAllAsync(string userId)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        var rows = await connection.QueryAsync<StashSlotRow>(
            $"{SelectStashSlots} WHERE user_id = @UserId ORDER BY slot",
            new { UserId = userId });
        return rows.Select(r => r.ToStashSlot()).ToList();
    }

    public async Task<IReadOnlyList<StashSlot>> GetEquippedAsync(IEnumerable<string> userIds)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        var rows = await connection.QueryAsync<StashSlotRow>(
            $"{SelectStashSlots} WHERE user_id = ANY(@UserIds) AND is_equipped",
            new { UserIds = userIds.ToArray() });
        return rows.Select(r => r.ToStashSlot()).ToList();
    }

    /// <summary>
    /// Returns all the user's stash slots and locks them until the transaction ends, so a second loadout change for
    /// the same user waits here until the first one has finished.
    /// </summary>
    public static async Task<IReadOnlyList<StashSlot>> GetAndLockAllAsync(string userId, DatabaseTransaction transaction)
    {
        var rows = await transaction.Connection.QueryAsync<StashSlotRow>(
            $"{SelectStashSlots} WHERE user_id = @UserId ORDER BY slot FOR UPDATE",
            new { UserId = userId },
            transaction.NpgsqlTransaction);
        return rows.Select(r => r.ToStashSlot()).ToList();
    }

    /// <summary>Equips <paramref name="equipSlot"/> and unequips <paramref name="unequipSlots"/>, in one statement.</summary>
    public static async Task SetEquippedAsync(string userId, int equipSlot, IEnumerable<int> unequipSlots, DatabaseTransaction transaction)
    {
        await transaction.Connection.ExecuteAsync(
            """
            UPDATE stash_slots
            SET is_equipped = (slot = @EquipSlot)
            WHERE user_id = @UserId AND (slot = @EquipSlot OR slot = ANY(@UnequipSlots))
            """,
            new { UserId = userId, EquipSlot = equipSlot, UnequipSlots = unequipSlots.ToArray() },
            transaction.NpgsqlTransaction);
    }

    /// <summary>Deletes the users' equipped items (they died in a match).</summary>
    public static async Task DeleteEquippedAsync(IEnumerable<string> userIds, DatabaseTransaction transaction)
    {
        await transaction.Connection.ExecuteAsync(
            "DELETE FROM stash_slots WHERE user_id = ANY(@UserIds) AND is_equipped",
            new { UserIds = userIds.ToArray() },
            transaction.NpgsqlTransaction);
    }

    public static async Task<int> GetFreeSlotCountAsync(string userId, DatabaseTransaction transaction)
    {
        var usedSlotCount = await transaction.Connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM stash_slots WHERE user_id = @UserId",
            new { UserId = userId },
            transaction.NpgsqlTransaction);
        return StashCapacity - usedSlotCount;
    }

    /// <summary>
    /// Puts the items, in order, into the user's lowest free slots until the stash is full, and returns the items that
    /// didn't fit. They go in unequipped unless <paramref name="equipped"/> is set. Finding the free slots and inserting
    /// happen in one transaction: the one given, or a new one if none is given.
    /// </summary>
    public async Task<List<Item>> AddItemsAsync(string userId, IReadOnlyList<Item> items, DatabaseTransaction? transaction = null, bool equipped = false)
    {
        if (transaction is not null)
        {
            return await AddItemsInTransactionAsync(userId, items, equipped, transaction);
        }

        await using var ownTransaction = await _databaseTransactionFactory.BeginAsync();
        var overflowItems = await AddItemsInTransactionAsync(userId, items, equipped, ownTransaction);
        await ownTransaction.CommitAsync();
        return overflowItems;
    }

    private static async Task<List<Item>> AddItemsInTransactionAsync(string userId, IReadOnlyList<Item> items, bool equipped, DatabaseTransaction transaction)
    {
        if (items.Count == 0)
        {
            return [];
        }

        var usedSlots = (await transaction.Connection.QueryAsync<int>(
            "SELECT slot FROM stash_slots WHERE user_id = @UserId",
            new { UserId = userId },
            transaction.NpgsqlTransaction)).ToHashSet();
        var freeSlots = Enumerable.Range(0, StashCapacity).Where(s => !usedSlots.Contains(s)).ToList();

        var rows = items.Zip(freeSlots, (item, slot) => new
        {
            UserId = userId,
            Slot = slot,
            ItemInstanceId = item.InstanceId,
            ItemConfigId = item.ConfigId,
            IsEquipped = equipped
        });

        // Dapper runs the insert once per row.
        await transaction.Connection.ExecuteAsync(
            """
            INSERT INTO stash_slots (user_id, slot, item_instance_id, item_config_id, is_equipped)
            VALUES (@UserId, @Slot, @ItemInstanceId, @ItemConfigId, @IsEquipped)
            """,
            rows,
            transaction.NpgsqlTransaction);

        return items.Skip(freeSlots.Count).ToList();
    }

    private class StashSlotRow
    {
        public string UserId { get; init; } = "";
        public int Slot { get; init; }
        public Guid ItemInstanceId { get; set; }
        public string ItemConfigId { get; init; } = "";
        public bool IsEquipped { get; init; }

        public StashSlot ToStashSlot() => new()
        {
            UserId = UserId,
            Slot = Slot,
            Item = new Item { InstanceId = ItemInstanceId, ConfigId = ItemConfigId },
            IsEquipped = IsEquipped
        };
    }
}
