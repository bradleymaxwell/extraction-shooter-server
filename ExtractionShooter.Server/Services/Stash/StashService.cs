using ExtractionShooter.Server.Errors;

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
    /// Equips the item in the slot. Returns false if the player is queued or in a match, where their loadout is locked
    /// until the GameHost deletes their ticket at match end.
    /// </summary>
    public async Task<bool> EquipAsync(string userId, int slot)
    {
        var stashSlot = await _stashRepository.GetAsync(userId, slot) ?? throw new ServiceException();
        var loadoutSlot = _itemCatalog.Get(stashSlot.Item.ConfigId).Slot;

        // Only one item per loadout slot (primary_weapon, armor, ...): unequip whatever is already in it.
        var equipped = await _stashRepository.GetEquippedAsync([userId]);
        var slotsToUnequip = equipped
            .Where(s => s.Slot != slot && _itemCatalog.Get(s.Item.ConfigId).Slot == loadoutSlot)
            .Select(s => s.Slot);

        return await _stashRepository.TrySetEquippedAsync(userId, slot, slotsToUnequip);
    }


    public async Task<object?> CraftAsync()
    {
        throw new NotImplementedException();
    }
}
