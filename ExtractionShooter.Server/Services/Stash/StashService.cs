using ExtractionShooter.Server.Errors;

namespace ExtractionShooter.Server.Services.Stash;

public class StashService
{
    private readonly StashRepository _stashRepository;
    
    public StashService(StashRepository stashRepository)
    {
        _stashRepository = stashRepository;
    }

    public async Task<object?> InsureAsync()
    {
        throw new NotImplementedException();
    }

    public async Task EquipAsync(string userId, int slot)
    {
        // TODO: lock equips until processing has finished
        var slotDocument = await _stashRepository.GetAsync(userId, slot);
        if (slotDocument is null || string.IsNullOrWhiteSpace(slotDocument.ItemId))
        {
            throw new ServiceException();
        }
        
        // TODO: try get the config of the item, and get the loadout slot type for the item then equip
        await _stashRepository.EquipAsync(userId, slotDocument.ItemId, LoadoutSlotType.PrimaryWeapon);
    }


    public async Task<object?> CraftAsync()
    {
        throw new NotImplementedException();
    }
}