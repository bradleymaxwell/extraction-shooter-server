using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Inbox;
using ExtractionShooter.Server.Services.Sqs;
using ExtractionShooter.Server.Services.Stash;

namespace ExtractionShooter.Server.Services.Matches;

public class MatchService
{
    public const string MapId = "summoners_rift";
    private const int MinPlayersPerMatch = 6;
    private const int MaxPlayersPerMatch = 12;
    // Loadout score spread a ticket accepts widens the longer it waits: up to 10s, up to 20s, then any spread.
    private static readonly TimeSpan BaseToleranceWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExtendedToleranceWait = TimeSpan.FromSeconds(20);
    private const int BaseLoadoutScoreSpreadTolerance = 350;
    private const int ExtendedLoadoutScoreSpreadTolerance = 700;
    // Matches last 30s; if a GameHost hasn't deleted its tickets well after that, assume it died and free the players.
    private static readonly TimeSpan StaleMatchedTicketAge = TimeSpan.FromMinutes(2);
    private readonly MatchRepository _matchRepository;
    private readonly StashRepository _stashRepository;
    private readonly InboxRepository _inboxRepository;
    private readonly DatabaseTransactionFactory _databaseTransactionFactory;
    private readonly ItemCatalog _itemCatalog;
    private readonly SqsService _sqsService;

    public MatchService(
        MatchRepository matchRepository,
        StashRepository stashRepository,
        InboxRepository inboxRepository,
        DatabaseTransactionFactory databaseTransactionFactory,
        ItemCatalog itemCatalog,
        SqsService sqsService)
    {
        _matchRepository = matchRepository;
        _stashRepository = stashRepository;
        _inboxRepository = inboxRepository;
        _databaseTransactionFactory = databaseTransactionFactory;
        _itemCatalog = itemCatalog;
        _sqsService = sqsService;
    }
    
    /// <summary>
    /// Queues the group. Returns false if any of the players is already queued or in a match. Players stay on their
    /// ticket until the GameHost deletes it when their match ends.
    /// </summary>
    public async Task<bool> QueueAsync(HashSet<string> userIds, string mapId)
    {
        // TODO: get the userIds from a server group rather than relying on client saying what users are in a group
        // The group's average loadout score; a player with nothing equipped counts as 0.
        var equipped = await _stashRepository.GetEquippedAsync(userIds);
        var totalGearScore = equipped.Sum(s => _itemCatalog.Get(s.Item.ConfigId).GearScore);
        var loadoutScore = (int)Math.Round(totalGearScore / (double)userIds.Count);
        var ticket = new MatchQueueTicket(Guid.NewGuid(), userIds, mapId, DateTime.UtcNow, loadoutScore);
        return await _matchRepository.TryAddTicketToQueueAsync(ticket);
    }

    /// <summary>
    /// Frees players whose GameHost never deleted their tickets after the match. Returns how many tickets were deleted.
    /// Doesn't need the queue-processing lock: running it on several instances at once is harmless.
    /// </summary>
    public async Task<int> DeleteStaleMatchedTicketsAsync()
    {
        return await _matchRepository.DeleteStaleMatchedTicketsAsync(StaleMatchedTicketAge);
    }

    public async Task<MatchStatus> GetStatusAsync(string userId)
    {
        return await _matchRepository.GetPlayerStatusAsync(userId);
    }

    /// <summary>Fills each player's <see cref="Player.Loadout"/> with their equipped stash items.</summary>
    public async Task LoadLoadoutsAsync(IReadOnlyCollection<Player> players)
    {
        var equipped = await _stashRepository.GetEquippedAsync(players.Select(p => p.Id));
        var itemsByUserId = equipped.ToLookup(s => s.UserId, s => s.Item);
        foreach (var player in players)
        {
            player.Loadout.AddRange(itemsByUserId[player.Id]);
        }
    }

    /// <summary>
    /// Updates the players' stashes when a match ends, in one transaction: dead players lose their equipped items,
    /// extracted players keep theirs and get their backpack items added to their stash. Extracted items that don't fit
    /// in a full stash go to the player's inbox instead; those are returned by user ID.
    /// </summary>
    public async Task ApplyMatchResultsAsync(IEnumerable<Player> players)
    {
        var playerList = players.ToList();
        var deadUserIds = playerList
            .Where(p => p.State == PlayerState.Dead)
            .Select(p => p.Id)
            .ToList();
        var extractedPlayers = playerList.Where(p => p.State == PlayerState.Extracted).ToList();

        await using var transaction = await _databaseTransactionFactory.BeginAsync();
        await StashRepository.DeleteEquippedAsync(deadUserIds, transaction);

        var overflowItemsByUserId = new Dictionary<string, List<Item>>();
        foreach (var player in extractedPlayers)
        {
            var overflowItems = await _stashRepository.AddItemsAsync(player.Id, player.Backpack.Items.ToList(), transaction);
            if (overflowItems.Count > 0)
            {
                overflowItemsByUserId[player.Id] = overflowItems;
            }
        }

        await _inboxRepository.AddItemsAsync(overflowItemsByUserId, transaction);
        await transaction.CommitAsync();
    }

    public async Task ProcessTicketsAsync(int batchSize, CancellationToken stoppingToken)
    {
        // Only one API instance processes the queue per tick; the rest skip it. Released when this method returns.
        await using var queueLock = await _matchRepository.TryLockQueueProcessingAsync(stoppingToken);
        if (queueLock is null)
        {
            return;
        }

        var ticketsBatch = await _matchRepository.GetOldestTicketsFromQueueAsync(MapId, batchSize);
        if (ticketsBatch.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var matchedTickets = new HashSet<Guid>();
        foreach (var ticket in ticketsBatch)
        {   
            if (matchedTickets.Contains(ticket.Id))
            {
                continue;
            }
            
            var tolerance = GetSpreadTolerance(ticket, now);
            var limit = MaxPlayersPerMatch - ticket.UserIds.Count; // limiting to this because minimum team size is 1, so this is the maximum teams that a team can match with
            var (minCandidateScore, maxCandidateScore) = tolerance is { } t
                ? (ticket.LoadoutScore - t, ticket.LoadoutScore + t)
                : (int.MinValue, int.MaxValue);
            var candidates = await _matchRepository.GetTicketsWithinLoadoutScoreRangeAsync(
                MapId,
                minCandidateScore,
                maxCandidateScore,
                limit);

            var currentMatchedTickets = new List<MatchQueueTicket> { ticket };
            var playerCount = ticket.UserIds.Count;
            var minScore = ticket.LoadoutScore;
            var maxScore = ticket.LoadoutScore;
            foreach (var candidate in candidates)
            {
                if (candidate.Id == ticket.Id)
                {
                    continue;
                }
                
                if (matchedTickets.Contains(candidate.Id))
                {
                    continue;
                }
                
                if (playerCount + candidate.UserIds.Count > MaxPlayersPerMatch)
                {
                    continue;
                }

                // Check if candidate can be added based on CURRENT match spread
                var newMin = Math.Min(minScore, candidate.LoadoutScore);
                var newMax = Math.Max(maxScore, candidate.LoadoutScore);
                var spread = newMax - newMin;

                // All tickets in the potential match (including candidate) must tolerate the NEW spread
                var potentialMatch = currentMatchedTickets.Append(candidate);
                var allTolerate = potentialMatch.All(t => GetSpreadTolerance(t, now) is not { } tolerance || tolerance >= spread);
                if (allTolerate)
                {
                    currentMatchedTickets.Add(candidate);
                    playerCount += candidate.UserIds.Count;
                    minScore = newMin;
                    maxScore = newMax;
                }

                if (playerCount == MaxPlayersPerMatch)
                {
                    break;
                }
            }

            if (playerCount < MinPlayersPerMatch)
            {
                continue;
            }

            // Publish before marking tickets matched: if publishing fails the tickets stay queued and get retried next tick.
            var message = new CreateMatchMessage(
                Guid.NewGuid(),
                MapId,
                currentMatchedTickets.Select(t => new CreateMatchMessage.Team(t.Id, t.UserIds)).ToList(),
                now);
            
            await _sqsService.SendMessageAsync(message, stoppingToken);
            await _matchRepository.MarkTicketsMatchedAsync(currentMatchedTickets.Select(t => t.Id), message.MatchId);
            foreach (var matchedTicket in currentMatchedTickets)
            {
                matchedTickets.Add(matchedTicket.Id);
            }
        }
    }

    /// <summary>The loadout score spread the ticket accepts right now, or null once it accepts any spread.</summary>
    private static int? GetSpreadTolerance(MatchQueueTicket ticket, DateTime now)
    {
        var waited = now - ticket.JoinedAt;
        if (waited <= BaseToleranceWait)
        {
            return BaseLoadoutScoreSpreadTolerance;
        }

        if (waited <= ExtendedToleranceWait)
        {
            return ExtendedLoadoutScoreSpreadTolerance;
        }

        return null;
    }
}