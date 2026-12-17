namespace ExtractionShooter.Server.Services.Stash;

public class StashService
{
    private readonly StashRepository _stashRepository;
    private readonly ItemCatalog _itemCatalog;
    
    public StashService(StashRepository stashRepository, ItemCatalog itemCatalog)
    {
        _stashRepository = stashRepository;
        _itemCatalog = itemCatalog;
    }

    public async Task<object?> InsureAsync()
    {
        throw new NotImplementedException();
    }

    /// <summary>
    /// Equips the highest gear score item the player has for each slot type (primary_weapon, armor, ...) and unequips
    /// everything else. Slot types with no items in the stash are left empty. Returns false if the player is queued or
    /// in a match, where their loadout is locked until the GameHost deletes their ticket at match end.
    /// </summary>
    public async Task<bool> EquipBestAsync(string userId)
    {
        var stashSlots = await _stashRepository.GetAllAsync(userId);
        if (stashSlots.Count == 0)
        {
            return true; // nothing to equip
        }

        // On a gear score tie, keep whichever is already equipped, then the lowest slot number.
        var bestSlots = stashSlots
            .GroupBy(s => _itemCatalog.Get(s.Item.ConfigId).Slot)
            .Select(slotType => slotType
                .OrderByDescending(s => _itemCatalog.Get(s.Item.ConfigId).GearScore)
                .ThenByDescending(s => s.IsEquipped)
                .ThenBy(s => s.Slot)
                .First()
                .Slot);

        return await _stashRepository.TrySetEquippedAsync(userId, bestSlots);
    }


    public async Task<object?> CraftAsync()
    {
        throw new NotImplementedException();
    }
}
