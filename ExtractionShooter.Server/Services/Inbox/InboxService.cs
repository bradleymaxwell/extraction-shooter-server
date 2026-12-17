using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Matches;
using ExtractionShooter.Server.Services.Stash;

namespace ExtractionShooter.Server.Services.Inbox;

public class InboxService
{
    private readonly InboxRepository _inboxRepository;
    private readonly StashRepository _stashRepository;
    private readonly DatabaseTransactionFactory _databaseTransactionFactory;

    public InboxService(InboxRepository inboxRepository, StashRepository stashRepository, DatabaseTransactionFactory databaseTransactionFactory)
    {
        _inboxRepository = inboxRepository;
        _stashRepository = stashRepository;
        _databaseTransactionFactory = databaseTransactionFactory;
    }

    public async Task<IReadOnlyList<Item>> GetAsync(string userId)
    {
        return await _inboxRepository.GetItemsAsync(userId);
    }

    /// <summary>
    /// Moves the requested inbox items into the player's lowest free stash slots, in the order requested, until the
    /// stash is full. IDs that aren't in the player's inbox are ignored. Runs in one transaction so an item is never in
    /// both or neither. Returns null if the player is queued or in a match (their stash is updated when the match ends).
    /// </summary>
    public async Task<InboxClaimResult?> ClaimAsync(string userId, IReadOnlyList<Guid> itemInstanceIds)
    {
        await using var transaction = await _databaseTransactionFactory.BeginAsync();
        if (await MatchRepository.IsPlayerMatchLockedAsync(userId, transaction))
        {
            return null;
        }

        // Inbox first: it locks the rows, so a concurrent claim can't read the same free slots.
        var inboxItems = await InboxRepository.GetAndLockItemsAsync(userId, transaction);
        var inboxItemsById = inboxItems.ToDictionary(i => i.InstanceId);
        var requestedItems = itemInstanceIds
            .Distinct()
            .Where(inboxItemsById.ContainsKey)
            .Select(id => inboxItemsById[id])
            .ToList();
        if (requestedItems.Count == 0)
        {
            return new InboxClaimResult([], inboxItems.Count);
        }

        var freeSlotCount = await StashRepository.GetFreeSlotCountAsync(userId, transaction);
        var itemsToClaim = requestedItems.Take(freeSlotCount).ToList();

        await InboxRepository.RemoveItemsAsync(itemsToClaim.Select(i => i.InstanceId), transaction);
        await _stashRepository.AddItemsAsync(userId, itemsToClaim, transaction);
        await transaction.CommitAsync();

        return new InboxClaimResult(itemsToClaim, inboxItems.Count - itemsToClaim.Count);
    }
}
