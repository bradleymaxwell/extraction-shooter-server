namespace ExtractionShooter.Server.Services.Matches;

public class Player
{
    public required string Id { get; init; }
    public required Guid TeamId { get; init; }
    public Backpack Backpack { get; } = new();
    public PlayerState State { get; set; } = PlayerState.Alive;
}