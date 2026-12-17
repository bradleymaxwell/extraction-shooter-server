namespace ExtractionShooter.Server.Api.Contracts;

/// <param name="ItemInstanceIds">The inbox items to claim, in priority order: if the stash fills up, the first ones win.</param>
public record ClaimInboxRequest(string UserId, IReadOnlyList<Guid> ItemInstanceIds);
