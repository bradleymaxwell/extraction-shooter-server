using Newtonsoft.Json;

namespace ExtractionShooter.Server.Services.Stash;

public record ItemConfig
{
    [JsonProperty("id")]
    public required string Id { get; init; }

    [JsonProperty("name")]
    public required string Name { get; init; }

    [JsonProperty("slot")]
    public required string Slot { get; init; }

    [JsonProperty("rarity")]
    public required string Rarity { get; init; }

    [JsonProperty("gear_score")]
    public int GearScore { get; init; }

    /// <summary>Relative drop weight. The values in items.json don't sum to 100, so they're weighted against each other.</summary>
    [JsonProperty("spawn_chance_pct")]
    public double SpawnChancePercentage { get; init; }
}
