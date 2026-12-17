using Dapper;
using Npgsql;

namespace ExtractionShooter.Server.Services.Stash;

public class StashRepository
{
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

    /// <summary>Equips <paramref name="equipSlot"/> and unequips <paramref name="unequipSlots"/> in one statement.</summary>
    public async Task SetEquippedAsync(string userId, int equipSlot, IEnumerable<int> unequipSlots)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await connection.ExecuteAsync(
            """
            UPDATE stash_slots
            SET is_equipped = (slot = @EquipSlot)
            WHERE user_id = @UserId AND (slot = @EquipSlot OR slot = ANY(@UnequipSlots))
            """,
            new { UserId = userId, EquipSlot = equipSlot, UnequipSlots = unequipSlots.ToArray() });
    }

    private class StashSlotRow
    {
        public string UserId { get; set; } = "";
        public int Slot { get; set; }
        public Guid ItemInstanceId { get; set; }
        public string ItemConfigId { get; set; } = "";
        public bool IsEquipped { get; set; }

        public StashSlot ToStashSlot() => new()
        {
            UserId = UserId,
            Slot = Slot,
            Item = new Item { InstanceId = ItemInstanceId, ConfigId = ItemConfigId },
            IsEquipped = IsEquipped
        };
    }
}
