using ExtractionShooter.Server.Services.Stash;

namespace ExtractionShooter.Server.Services.Matches;

public class Player
{
    public required string Id { get; init; }
    public required Guid TeamId { get; init; }
    public Backpack Backpack { get; } = new();
    /// <summary>The player's equipped items from their stash, loaded when the match starts.</summary>
    public List<Item> Loadout { get; } = [];
    public PlayerState State { get; set; } = PlayerState.Alive;
}