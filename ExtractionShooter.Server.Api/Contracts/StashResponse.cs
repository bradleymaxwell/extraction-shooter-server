namespace ExtractionShooter.Server.Api.Contracts;

public record StashResponse(IReadOnlyList<StashResponse.StashSlot> Slots)
{
    public record StashSlot(int Slot, Guid InstanceId, string ConfigId, bool IsEquipped);
}
