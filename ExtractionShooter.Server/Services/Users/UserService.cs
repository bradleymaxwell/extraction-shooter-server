using ExtractionShooter.Server.Services.Stash;

namespace ExtractionShooter.Server.Services.Users;

public class UserService
{
    // Starting loadout size: a full kit (one item per slot type), a partial kit (2 or 3 items), or a single item.
    private const double FullKitChance = 0.70;
    private const double PartialKitChance = 0.20;
    private const int MinPartialKitSize = 2;
    private const int MaxPartialKitSize = 3;

    // Each starting item's rarity. Chances sum to 1.
    private static readonly (string Rarity, double Chance)[] RarityChances =
    [
        ("common", 0.45),
        ("uncommon", 0.30),
        ("rare", 0.15),
        ("epic", 0.07),
        ("legendary", 0.03)
    ];

    private readonly StashRepository _stashRepository;
    private readonly ItemCatalog _itemCatalog;

    public UserService(StashRepository stashRepository, ItemCatalog itemCatalog)
    {
        _stashRepository = stashRepository;
        _itemCatalog = itemCatalog;
    }

    /// <summary>Creates a user with a new ID and a random starting loadout, equipped in their stash.</summary>
    public async Task<CreatedUser> CreateAsync()
    {
        // TODO: store users (and check they exist on other endpoints) once there's auth
        var userId = Guid.NewGuid().ToString();
        var loadout = RollStartingLoadout();
        await _stashRepository.AddItemsAsync(userId, loadout, equipped: true);
        return new CreatedUser(userId);
    }

    private List<Item> RollStartingLoadout()
    {
        return _itemCatalog.SlotTypes
            .OrderBy(_ => Random.Shared.Next())
            .Take(RollKitSize())
            .Select(slotType =>
            {
                var candidates = _itemCatalog.GetBySlotAndRarity(slotType, RollRarity());
                return new Item { ConfigId = candidates[Random.Shared.Next(candidates.Count)].Id };
            })
            .ToList();
    }

    private int RollKitSize()
    {
        var roll = Random.Shared.NextDouble();
        if (roll < FullKitChance)
        {
            return _itemCatalog.SlotTypes.Count;
        }

        if (roll < FullKitChance + PartialKitChance)
        {
            return Random.Shared.Next(MinPartialKitSize, MaxPartialKitSize + 1);
        }

        return 1;
    }

    private static string RollRarity()
    {
        var roll = Random.Shared.NextDouble();
        foreach (var (rarity, chance) in RarityChances)
        {
            roll -= chance;
            if (roll < 0)
            {
                return rarity;
            }
        }

        return RarityChances[^1].Rarity; // floating point leftovers
    }
}
