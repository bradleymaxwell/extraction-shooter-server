using ExtractionShooter.Server.Services.Stash;

namespace ExtractionShooter.Server.Services.Inbox;

/// <param name="ClaimedItems">Items moved into the stash, highest gear score first.</param>
/// <param name="RemainingCount">Items left in the inbox because the stash is full.</param>
public record InboxClaimResult(IReadOnlyList<Item> ClaimedItems, int RemainingCount);
