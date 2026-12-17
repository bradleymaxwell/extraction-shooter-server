namespace ExtractionShooter.Server.Services.Stash;

public class StashSlot
{
    public required string UserId { get; init; }
    public required int Slot { get; init; }
    public required Item Item { get; init; }
    public bool IsEquipped { get; init; }
}
