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

    public async Task EquipAsync(string userId, int slot)
    {
        // TODO: lock equips until processing has finished
        var stashSlot = await _stashRepository.GetAsync(userId, slot) ?? throw new ServiceException();
        var loadoutSlot = _itemCatalog.Get(stashSlot.Item.ConfigId).Slot;

        // Only one item per loadout slot (primary_weapon, armor, ...): unequip whatever is already in it.
        var equipped = await _stashRepository.GetEquippedAsync([userId]);
        var slotsToUnequip = equipped
            .Where(s => s.Slot != slot && _itemCatalog.Get(s.Item.ConfigId).Slot == loadoutSlot)
            .Select(s => s.Slot);

        await _stashRepository.SetEquippedAsync(userId, slot, slotsToUnequip);
    }


    public async Task<object?> CraftAsync()
    {
        throw new NotImplementedException();
    }
}
