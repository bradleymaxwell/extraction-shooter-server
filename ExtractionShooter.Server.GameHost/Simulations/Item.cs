namespace ExtractionShooter.Server.GameHost.Matches;

/// <summary>A single instance of an item, pointing at its config in items.json.</summary>
public class Item
{
    public Guid InstanceId { get; } = Guid.NewGuid();
    public required string ConfigId { get; init; }
}
