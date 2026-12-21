using System.Diagnostics;
using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Inbox;
using ExtractionShooter.Server.Services.Metrics;
using ExtractionShooter.Server.Services.Sqs;
using ExtractionShooter.Server.Services.Stash;
using Microsoft.Extensions.Logging;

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
    // A party that hasn't been matched this long after queueing times out and leaves the queue.
    private static readonly TimeSpan MaxQueueTime = TimeSpan.FromSeconds(30);
    // Matches last 30s; if a GameHost hasn't deleted its tickets well after that, assume it died and free the players.
    private static readonly TimeSpan StaleMatchedTicketAge = TimeSpan.FromMinutes(2);
    private readonly MatchRepository _matchRepository;
    private readonly StashRepository _stashRepository;
    private readonly InboxRepository _inboxRepository;
    private readonly DatabaseTransactionFactory _databaseTransactionFactory;
    private readonly ItemCatalog _itemCatalog;
    private readonly SqsService _sqsService;
    private readonly MetricsService _metricsService;
    private readonly ILogger<MatchService> _logger;

    public MatchService(
        MatchRepository matchRepository,
        StashRepository stashRepository,
        InboxRepository inboxRepository,
        DatabaseTransactionFactory databaseTransactionFactory,
        ItemCatalog itemCatalog,
        SqsService sqsService,
        MetricsService metricsService,
        ILogger<MatchService> logger)
    {
        _matchRepository = matchRepository;
        _stashRepository = stashRepository;
        _inboxRepository = inboxRepository;
        _databaseTransactionFactory = databaseTransactionFactory;
        _itemCatalog = itemCatalog;
        _sqsService = sqsService;
        _metricsService = metricsService;
        _logger = logger;
    }
    
    /// <summary>
    /// Queues the group. Returns false if any of the players is already queued or in a match. Players stay on their
    /// ticket until the GameHost deletes it when their match ends.
    /// </summary>
    public async Task<bool> QueueAsync(HashSet<string> userIds, string mapId)
    {
        // TODO: get the userIds from a server group rather than relying on client saying what users are in a group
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

        // The oldest tickets, so a queue longer than the batch still serves whoever has waited longest.
        var tickets = await _matchRepository.GetOldestTicketsFromQueueAsync(MapId, batchSize);
        if (tickets.Count == 0)
        {
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var now = DateTime.UtcNow;
        var matches = AssembleMatches(tickets, now);
        var assembleTime = stopwatch.Elapsed;
        // Tickets still unmatched after this tick's matching that queued before this time leave the queue.
        var queueTimeoutCutoff = now - MaxQueueTime;
        var anyTimedOut = tickets.Any(t => t.JoinedAt < queueTimeoutCutoff);
        if (matches.Count == 0 && !anyTimedOut)
        {
            return;
        }

        var messages = matches
            .Select(match => new CreateMatchMessage(
                Guid.NewGuid(),
                MapId,
                match.Select(t => new CreateMatchMessage.Team(t.Id, t.UserIds)).ToList(),
                now))
            .ToList();

        // Mark the tickets, publish, then commit, so tickets are only out of the queue if their match was published.
        // Matches whose message SQS didn't take are put back in the queue before committing and retried next tick.
        await using var transaction = await _databaseTransactionFactory.BeginAsync();
        var assignments = messages
            .SelectMany(m => m.Teams.Select(team => (team.TicketId, m.MatchId)))
            .ToList();
        IReadOnlyList<CreateMatchMessage> failed = [];
        var markTime = assembleTime;
        var publishTime = assembleTime;
        if (messages.Count > 0)
        {
            await MatchRepository.MarkTicketsMatchedAsync(assignments, transaction);
            markTime = stopwatch.Elapsed;

            failed = await _sqsService.SendMessageBatchAsync(messages, stoppingToken);
            publishTime = stopwatch.Elapsed;
            if (failed.Count > 0)
            {
                await MatchRepository.UnmarkTicketsMatchedAsync(failed.Select(m => m.MatchId), transaction);
            }
        }

        // After matching, so a ticket gets every chance to match before it times out; tickets just matched are no
        // longer queued, so they're kept.
        var timedOutCount = anyTimedOut
            ? await MatchRepository.DeleteQueuedTicketsJoinedBeforeAsync(MapId, queueTimeoutCutoff, transaction)
            : 0;

        await transaction.CommitAsync();

        // Queue time of every ticket whose match was published (committed above), i.e. per party.
        var failedIds = failed.Select(m => m.MatchId).ToHashSet();
        _metricsService.RecordQueueTimes(matches
            .Zip(messages)
            .Where(pair => !failedIds.Contains(pair.Second.MatchId))
            .SelectMany(pair => pair.First.Select(ticket => now - ticket.JoinedAt)));

        _logger.LogInformation(
            "Queue tick: {TicketCount} tickets, {MatchCount} matches ({MatchedTicketCount} tickets), {FailedCount} failed to publish, " +
            "{TimedOutCount} tickets timed out; assemble {AssembleMs:F1}ms, mark {MarkMs:F1}ms, publish {PublishMs:F1}ms, total {TotalMs:F1}ms",
            tickets.Count,
            messages.Count - failed.Count,
            assignments.Count - failed.Sum(m => m.Teams.Count),
            failed.Count,
            timedOutCount,
            assembleTime.TotalMilliseconds,
            (markTime - assembleTime).TotalMilliseconds,
            (publishTime - markTime).TotalMilliseconds,
            stopwatch.Elapsed.TotalMilliseconds);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            foreach (var message in messages.Where(m => !failedIds.Contains(m.MatchId)))
            {
                _logger.LogDebug(
                    "Published match {MatchId} with tickets {TicketIds}",
                    message.MatchId,
                    string.Join(",", message.Teams.Select(t => t.TicketId)));
            }
        }
    }

    /// <summary>
    /// Groups queued tickets into matches. Oldest tickets go first: each one anchors a match and takes the unmatched
    /// tickets closest to it by loadout score, as long as every ticket in the match accepts the resulting score spread
    /// for how long it has waited. Anchors that can't reach <see cref="MinPlayersPerMatch"/> stay queued.
    /// </summary>
    private static List<List<MatchQueueTicket>> AssembleMatches(IReadOnlyList<MatchQueueTicket> tickets, DateTime now)
    {
        var ticketsOrderedByScore = tickets.OrderBy(t => t.LoadoutScore).ToArray();
        var tolerances = ticketsOrderedByScore.Select(t => GetSpreadTolerance(t, now)).ToArray();

        // Unmatched tickets form a doubly linked list in score order, so walking outwards from an anchor skips
        // tickets already taken by earlier matches. -1 means no neighbour.
        var previous = new int[ticketsOrderedByScore.Length];
        var next = new int[ticketsOrderedByScore.Length];
        for (var i = 0; i < ticketsOrderedByScore.Length; i++)
        {
            previous[i] = i - 1;
            next[i] = i + 1 < ticketsOrderedByScore.Length ? i + 1 : -1;
        }

        var matched = new bool[ticketsOrderedByScore.Length];
        var anchorOrder = Enumerable.Range(0, ticketsOrderedByScore.Length).OrderBy(i => ticketsOrderedByScore[i].JoinedAt);
        var matches = new List<List<MatchQueueTicket>>();
        foreach (var anchor in anchorOrder)
        {
            if (matched[anchor])
            {
                continue;
            }

            var members = TryBuildMatch(anchor, ticketsOrderedByScore, tolerances, previous, next);
            if (members is null)
            {
                continue;
            }

            foreach (var member in members)
            {
                matched[member] = true;
                Unlink(member, previous, next);
            }

            matches.Add(members.Select(i => ticketsOrderedByScore[i]).ToList());
        }

        return matches;
    }

    /// <summary>The members' indexes into <paramref name="byScore"/>, or null if the anchor can't make a match yet.</summary>
    private static List<int>? TryBuildMatch(
        int anchor,
        MatchQueueTicket[] byScore,
        int[] tolerances,
        int[] previous,
        int[] next)
    {
        var members = new List<int> { anchor };
        var playerCount = byScore[anchor].UserIds.Count;
        var minScore = byScore[anchor].LoadoutScore;
        var maxScore = minScore;
        // The smallest spread any member accepts; a match's spread can't exceed it.
        var matchTolerance = tolerances[anchor];

        var lower = previous[anchor];
        var upper = next[anchor];
        while (playerCount < MaxPlayersPerMatch)
        {
            // Past the match's tolerance on one side, everything further that way is too far as well.
            if (lower != -1 && maxScore - byScore[lower].LoadoutScore > matchTolerance)
            {
                lower = -1;
            }

            if (upper != -1 && byScore[upper].LoadoutScore - minScore > matchTolerance)
            {
                upper = -1;
            }

            if (lower == -1 && upper == -1)
            {
                break;
            }

            // Take whichever side's next ticket is closer to the anchor.
            var anchorScore = byScore[anchor].LoadoutScore;
            var takeLower = upper == -1
                || (lower != -1 && anchorScore - byScore[lower].LoadoutScore <= byScore[upper].LoadoutScore - anchorScore);
            var candidate = takeLower ? lower : upper;
            if (takeLower)
            {
                lower = previous[lower];
            }
            else
            {
                upper = next[upper];
            }

            var candidateTicket = byScore[candidate];
            if (playerCount + candidateTicket.UserIds.Count > MaxPlayersPerMatch)
            {
                continue;
            }

            var newMin = Math.Min(minScore, candidateTicket.LoadoutScore);
            var newMax = Math.Max(maxScore, candidateTicket.LoadoutScore);
            var newTolerance = Math.Min(matchTolerance, tolerances[candidate]);
            if (newMax - newMin > newTolerance)
            {
                continue;
            }

            members.Add(candidate);
            playerCount += candidateTicket.UserIds.Count;
            minScore = newMin;
            maxScore = newMax;
            matchTolerance = newTolerance;
        }

        return playerCount >= MinPlayersPerMatch ? members : null;
    }

    private static void Unlink(int index, int[] previous, int[] next)
    {
        if (previous[index] != -1)
        {
            next[previous[index]] = next[index];
        }

        if (next[index] != -1)
        {
            previous[next[index]] = previous[index];
        }
    }

    /// <summary>The loadout score spread the ticket accepts right now; int.MaxValue once it accepts any spread.</summary>
    private static int GetSpreadTolerance(MatchQueueTicket ticket, DateTime now)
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

        return int.MaxValue;
    }
}
