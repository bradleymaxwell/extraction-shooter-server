using ExtractionShooter.Server.Services.Stash;

namespace ExtractionShooter.Server.Services.Matches;

public class Backpack
{
    private const int BackpackSize = 15;
    private List<BackpackSlot> Slots { get; } = [];
    
    public Backpack()
    {
        for (var i = 0; i < BackpackSize; i++)
        {
            Slots.Add(new BackpackSlot());
        }
    }

    public IEnumerable<Item> Items => Slots.Where(s => s.Item is not null).Select(s => s.Item!);

    /// <summary>True if there's a free slot, or the item beats the lowest gear score item in the backpack.</summary>
    public bool WantsItem(Item item, ItemCatalog catalog)
    {
        return Slots.Any(s => s.Item is null) || GetLowestScoringSlot(catalog).Score < catalog.Get(item.ConfigId).GearScore;
    }

    /// <summary>
    /// Puts the item in a free slot, or replaces the lowest gear score item if the new one beats it
    /// (the replaced item is left behind). Returns false if the item wasn't taken.
    /// </summary>
    public bool TryLoot(Item item, ItemCatalog catalog)
    {
        var freeSlot = Slots.FirstOrDefault(s => s.Item is null);
        if (freeSlot is not null)
        {
            freeSlot.Item = item;
            return true;
        }

        var (lowestSlot, lowestScore) = GetLowestScoringSlot(catalog);
        if (lowestScore >= catalog.Get(item.ConfigId).GearScore)
        {
            return false;
        }

        lowestSlot.Item = item;
        return true;
    }

    /// <summary>Empties the backpack and returns what was in it.</summary>
    public List<Item> DropAll()
    {
        var dropped = Items.ToList();
        foreach (var slot in Slots)
        {
            slot.Item = null;
        }

        return dropped;
    }

    // Only called when the backpack is full, so every slot has an item.
    private (BackpackSlot Slot, int Score) GetLowestScoringSlot(ItemCatalog catalog)
    {
        return Slots
            .Select(s => (Slot: s, Score: catalog.Get(s.Item!.ConfigId).GearScore))
            .MinBy(s => s.Score);
    }
}
