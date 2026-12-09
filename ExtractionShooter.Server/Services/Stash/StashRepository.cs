using ExtractionShooter.Server.Infrastructure;

namespace ExtractionShooter.Server.Services.Stash;

public class StashRepository
{
    private readonly DynamoRepository _dynamoRepository;
    
    public StashRepository(DynamoRepository dynamoRepository)
    {
        _dynamoRepository = dynamoRepository;
    }

    public async Task<StashSlotDocument?> GetAsync(string userId, int slot)
    {
        return await _dynamoRepository.GetAsync<StashSlotDocument>(userId, slot);
    }

    public async Task EquipAsync(string userId, string itemId, LoadoutSlotType slotType)
    {
        await _dynamoRepository.MutateAsync<LoadoutDocument>(userId, document =>
        {
            document.EquippedItemIdsBySlotType[slotType] = itemId;
        });
    }
}