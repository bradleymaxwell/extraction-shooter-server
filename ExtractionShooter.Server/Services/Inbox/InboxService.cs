using ExtractionShooter.Server.Services.Stash;

namespace ExtractionShooter.Server.Services.Inbox;

public class InboxService
{
    private readonly InboxRepository _inboxRepository;

    public InboxService(InboxRepository inboxRepository)
    {
        _inboxRepository = inboxRepository;
    }

    /// <summary>Adds the items to each user's inbox. The inbox has no cap.</summary>
    public async Task AddItemsAsync(IReadOnlyDictionary<string, List<Item>> itemsByUserId)
    {
        await _inboxRepository.AddItemsAsync(itemsByUserId);
    }
}
