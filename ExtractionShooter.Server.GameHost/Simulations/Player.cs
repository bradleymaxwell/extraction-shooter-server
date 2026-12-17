namespace ExtractionShooter.Server.GameHost.Matches;

public class Player
{
    public required string Id { get; set; }
    public required Guid TeamId { get; set; }
    public Backpack Backpack { get; } = new();
    public PlayerState State { get; set; } = PlayerState.Alive;
}