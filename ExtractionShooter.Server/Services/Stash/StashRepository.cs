using Dapper;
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

    public StashRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<StashSlot?> GetAsync(string userId, int slot)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        var row = await connection.QuerySingleOrDefaultAsync<StashSlotRow>(
            $"{SelectStashSlots} WHERE user_id = @UserId AND slot = @Slot",
            new { UserId = userId, Slot = slot });
        return row?.ToStashSlot();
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
    /// Equips <paramref name="equipSlot"/> and unequips <paramref name="unequipSlots"/> in one statement. Changes
    /// nothing and returns false if the player is on a match ticket (queued or in a match).
    /// </summary>
    public async Task<bool> TrySetEquippedAsync(string userId, int equipSlot, IEnumerable<int> unequipSlots)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        var updated = await connection.ExecuteAsync(
            """
            UPDATE stash_slots
            SET is_equipped = (slot = @EquipSlot)
            WHERE user_id = @UserId AND (slot = @EquipSlot OR slot = ANY(@UnequipSlots))
              AND NOT EXISTS (SELECT 1 FROM match_ticket_players WHERE user_id = @UserId)
            """,
            new { UserId = userId, EquipSlot = equipSlot, UnequipSlots = unequipSlots.ToArray() });
        return updated > 0;
    }

    /// <summary>
    /// Applies a finished match in one transaction: dead players lose their equipped items, and extracted players'
    /// items are added as new rows in their lowest free slots. Returns the items that didn't fit because the
    /// stash is full, by user ID (only users with overflow are included).
    /// </summary>
    public async Task<Dictionary<string, List<Item>>> ApplyMatchResultsAsync(IReadOnlyCollection<string> deadUserIds, IReadOnlyDictionary<string, List<Item>> extractedItemsByUserId)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await connection.ExecuteAsync(
            "DELETE FROM stash_slots WHERE user_id = ANY(@UserIds) AND is_equipped",
            new { UserIds = deadUserIds.ToArray() },
            transaction);

        var overflowItemsByUserId = new Dictionary<string, List<Item>>();
        foreach (var (userId, items) in extractedItemsByUserId)
        {
            if (items.Count == 0)
            {
                continue;
            }

            var usedSlots = (await connection.QueryAsync<int>(
                "SELECT slot FROM stash_slots WHERE user_id = @UserId",
                new { UserId = userId },
                transaction)).ToHashSet();
            var freeSlots = Enumerable.Range(0, StashCapacity).Where(s => !usedSlots.Contains(s)).ToList();
            if (items.Count > freeSlots.Count)
            {
                overflowItemsByUserId[userId] = items.Skip(freeSlots.Count).ToList();
            }

            var rows = items.Zip(freeSlots, (item, slot) => new
            {
                UserId = userId,
                Slot = slot,
                ItemInstanceId = item.InstanceId,
                ItemConfigId = item.ConfigId
            });

            // Dapper runs the insert once per row.
            await connection.ExecuteAsync(
                """
                INSERT INTO stash_slots (user_id, slot, item_instance_id, item_config_id)
                VALUES (@UserId, @Slot, @ItemInstanceId, @ItemConfigId)
                """,
                rows,
                transaction);
        }

        await transaction.CommitAsync();
        return overflowItemsByUserId;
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
