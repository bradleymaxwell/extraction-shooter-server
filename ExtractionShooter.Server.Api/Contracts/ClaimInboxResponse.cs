namespace ExtractionShooter.Server.Api.Contracts;

public record ClaimInboxResponse(IReadOnlyList<ClaimInboxResponse.ClaimedItem> ClaimedItems, int RemainingCount)
{
    public record ClaimedItem(Guid InstanceId, string ConfigId);
}
