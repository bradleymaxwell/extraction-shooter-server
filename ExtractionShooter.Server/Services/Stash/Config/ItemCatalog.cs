using Newtonsoft.Json;

namespace ExtractionShooter.Server.Services.Stash;

/// <summary>The item configs from items.json, which is embedded in this assembly.</summary>
public class ItemCatalog
{
    private const string ResourceName = "items.json";

    private readonly IReadOnlyList<ItemConfig> _items;
    private readonly Dictionary<string, ItemConfig> _itemsById;
    private readonly double _totalSpawnWeight;

    public ItemCatalog()
    {
        using var stream = typeof(ItemCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' not found.");
        using var reader = new StreamReader(stream);
        var file = JsonConvert.DeserializeObject<ItemsFile>(reader.ReadToEnd())
            ?? throw new InvalidOperationException($"'{ResourceName}' is empty.");

        _items = file.Items;
        _itemsById = file.Items.ToDictionary(i => i.Id);
        _totalSpawnWeight = file.Items.Sum(i => i.SpawnChancePercentage);
    }

    public ItemConfig Get(string itemId) => _itemsById[itemId];

    /// <summary>Picks a random item, weighted by each item's spawn chance.</summary>
    public ItemConfig RollSpawn(Random random)
    {
        var roll = random.NextDouble() * _totalSpawnWeight;
        foreach (var item in _items)
        {
            roll -= item.SpawnChancePercentage;
            if (roll < 0)
            {
                return item;
            }
        }

        return _items[^1];
    }

    private record ItemsFile([property: JsonProperty("items")] List<ItemConfig> Items);
}
