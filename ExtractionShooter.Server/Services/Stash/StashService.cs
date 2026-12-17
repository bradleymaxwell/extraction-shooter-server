using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Matches;

namespace ExtractionShooter.Server.Services.Stash;

public class StashService
{
    private readonly StashRepository _stashRepository;
    private readonly DatabaseTransactionFactory _databaseTransactionFactory;
    private readonly ItemCatalog _itemCatalog;

    public StashService(StashRepository stashRepository, DatabaseTransactionFactory databaseTransactionFactory, ItemCatalog itemCatalog)
    {
        _stashRepository = stashRepository;
        _databaseTransactionFactory = databaseTransactionFactory;
        _itemCatalog = itemCatalog;
    }

    public async Task<IReadOnlyList<StashSlot>> GetAsync(string userId)
    {
        return await _stashRepository.GetAllAsync(userId);
    }

    /// <summary>
    /// Equips the item in the given stash slot and unequips any equipped item of the same slot type (primary_weapon,
    /// armor, ...). The player's loadout is locked while they're queued or in a match.
    /// </summary>
    public async Task<EquipResult> EquipAsync(string userId, int slot)
    {
        await using var transaction = await _databaseTransactionFactory.BeginAsync();
        if (await MatchRepository.IsPlayerMatchLockedAsync(userId, transaction))
        {
            return EquipResult.MatchLocked;
        }

        var stashSlots = await StashRepository.GetAndLockAllAsync(userId, transaction);
        var slotToEquip = stashSlots.FirstOrDefault(s => s.Slot == slot);
        if (slotToEquip is null)
        {
            return EquipResult.SlotEmpty;
        }

        var slotType = _itemCatalog.Get(slotToEquip.Item.ConfigId).Slot;
        var slotsToUnequip = stashSlots
            .Where(s => s.IsEquipped && s.Slot != slot && _itemCatalog.Get(s.Item.ConfigId).Slot == slotType)
            .Select(s => s.Slot);

        await StashRepository.SetEquippedAsync(userId, slot, slotsToUnequip, transaction);
        await transaction.CommitAsync();
        return EquipResult.Equipped;
    }
}
