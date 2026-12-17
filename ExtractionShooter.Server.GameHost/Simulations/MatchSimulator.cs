using ExtractionShooter.Server.Services.Matches;
using ExtractionShooter.Server.Services.Stash;

namespace ExtractionShooter.Server.GameHost.Matches;

/// <summary>
/// Runs one match. Registered as transient: each match gets its own instance and state.
/// Time runs t = 0..30, one tick per second. At the start of each phase every player/team rolls once, and a
/// successful roll is scheduled for a random tick inside that phase's window.
/// </summary>
public class MatchSimulator
{
    private const int MatchLength = 30;
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    // Resource extraction: t = 5..9
    private const int LootPhaseStart = 5;
    private const int LootPhaseEnd = 10;
    private const double LootChance = 0.65;

    // Skirmishes: t = 10..19
    private const int SkirmishPhaseStart = 10;
    private const int SkirmishPhaseEnd = 20;
    private const double SkirmishEntryChance = 0.5;
    private const double SharedFateChance = 0.7;
    private const double SkirmishDeathChance = 0.3;

    // Extraction: t = 20..24
    private const int ExtractPhaseStart = 20;
    private const int ExtractPhaseEnd = 25;
    private const double ExtractChance = 0.65;

    private readonly ItemCatalog _itemCatalog;
    private readonly MatchRepository _matchRepository;
    private readonly MatchService _matchService;
    private readonly ILogger<MatchSimulator> _logger;
    private readonly Random _random = new();
    private readonly Dictionary<int, List<Action>> _scheduledEventsByTick = new();
    private Guid _matchId;
    private IDictionary<Guid, List<Player>> _teams = new Dictionary<Guid, List<Player>>();

    public MatchSimulator(ItemCatalog itemCatalog, MatchRepository matchRepository, MatchService matchService, ILogger<MatchSimulator> logger)
    {
        _itemCatalog = itemCatalog;
        _matchRepository = matchRepository;
        _matchService = matchService;
        _logger = logger;
    }

    public async Task PlayAsync(Guid matchId, IDictionary<Guid, List<Player>> teams)
    {
        _matchId = matchId;
        _teams = teams;
        try
        {
            await _matchService.LoadLoadoutsAsync(AllPlayers.ToList());
            _logger.LogInformation("[{MatchId}] Match started with {TeamCount} teams", _matchId, _teams.Count);
            using var timer = new PeriodicTimer(TickInterval);
            for (var t = 0; t <= MatchLength; t++)
            {
                Tick(t);
                if (t < MatchLength)
                {
                    await timer.WaitForNextTickAsync();
                }
            }

            _logger.LogInformation("[{MatchId}] Match finished", _matchId);
            await ApplyMatchResultsAsync();
        }
        catch (Exception ex)
        {
            // Runs fire-and-forget, so nothing else will see this exception.
            _logger.LogError(ex, "[{MatchId}] Match crashed", _matchId);
        }
        finally
        {
            await DeleteTicketsAsync();
        }
    }

    /// <summary>Updates the players' stashes. Only runs if the match finished, so a crashed match changes nothing.</summary>
    private async Task ApplyMatchResultsAsync()
    {
        try
        {
            var overflowItemsByUserId = await _matchService.ApplyMatchResultsAsync(AllPlayers);
            _logger.LogInformation("[{MatchId}] Stashes updated", _matchId);
            foreach (var (userId, items) in overflowItemsByUserId)
            {
                // Lost for now; these will go to the player's inbox once that exists.
                _logger.LogWarning(
                    "[{MatchId}] Player {PlayerId}'s stash is full, {ItemCount} extracted items didn't fit: {Items}",
                    _matchId, userId, items.Count, string.Join(", ", items.Select(i => i.ConfigId)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[{MatchId}] Failed to update stashes with the match results", _matchId);
        }
    }

    /// <summary>Deletes the match's tickets (the team keys are ticket IDs) so the players can queue again.</summary>
    private async Task DeleteTicketsAsync()
    {
        try
        {
            await _matchRepository.DeleteTicketsAsync(_teams.Keys);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[{MatchId}] Failed to delete tickets; the match queue worker will clean them up", _matchId);
        }
    }

    private IEnumerable<Player> AllPlayers => _teams.Values.SelectMany(p => p);

    /// <summary>Runs everything that happens at time <paramref name="t"/>.</summary>
    private void Tick(int t)
    {
        switch (t)
        {
            case LootPhaseStart:
                ScheduleLooting();
                break;
            case SkirmishPhaseStart:
                ScheduleSkirmishes();
                break;
            case ExtractPhaseStart:
                ScheduleExtractions();
                break;
            case MatchLength:
                EndMatch();
                break;
        }

        if (!_scheduledEventsByTick.Remove(t, out var events))
        {
            return;
        }
        
        foreach (var scheduledEvent in events)
        {
            scheduledEvent();
        }
    }

    private void Schedule(int windowStart, int windowEnd, Action action)
    {
        var t = _random.Next(windowStart, windowEnd);
        if (!_scheduledEventsByTick.TryGetValue(t, out var events))
        {
            events = [];
            _scheduledEventsByTick[t] = events;
        }

        events.Add(action);
    }

    private void ScheduleLooting()
    {
        foreach (var player in AllPlayers.Where(p => p.State == PlayerState.Alive))
        {
            if (_random.NextDouble() < LootChance)
            {
                Schedule(LootPhaseStart, LootPhaseEnd, () => LootEnvironment(player));
            }
        }
    }

    private void LootEnvironment(Player player)
    {
        if (player.State != PlayerState.Alive)
        {
            return;
        }

        // 60% 1 item, 30% 2 items, 10% 3 items
        var roll = _random.NextDouble();
        var itemCount = roll < 0.6 ? 1 : roll < 0.9 ? 2 : 3;
        for (var i = 0; i < itemCount; i++)
        {
            var config = _itemCatalog.RollSpawn(_random);
            var item = new Item { ConfigId = config.Id };
            var taken = player.Backpack.TryLoot(item, _itemCatalog);
            _logger.LogInformation(
                "[{MatchId}] Player {PlayerId} found {ItemId} ({GearScore}), instance {InstanceId}{Outcome}",
                _matchId, player.Id, config.Id, config.GearScore, item.InstanceId, taken ? "" : " but had no room for it");
        }
    }

    private void ScheduleSkirmishes()
    {
        var skirmishingTeamIds = _teams
            .Where(t => t.Value.Any(p => p.State == PlayerState.Alive) && _random.NextDouble() < SkirmishEntryChance)
            .Select(t => t.Key)
            .OrderBy(_ => _random.Next())
            .ToList();

        if (skirmishingTeamIds.Count < 2)
        {
            return;
        }

        // Split the shuffled teams into random groups of at least 2.
        var index = 0;
        while (index < skirmishingTeamIds.Count)
        {
            var remaining = skirmishingTeamIds.Count - index;
            var groupSize = _random.Next(2, remaining + 1);
            if (remaining - groupSize == 1)
            {
                groupSize++; // don't leave a single team without an opponent
            }

            var group = skirmishingTeamIds.GetRange(index, groupSize);
            Schedule(SkirmishPhaseStart, SkirmishPhaseEnd, () => Skirmish(group));
            index += groupSize;
        }
    }

    private void Skirmish(List<Guid> teamIds)
    {
        var participants = teamIds
            .SelectMany(id => _teams[id])
            .Where(p => p.State == PlayerState.Alive)
            .ToList();

        if (participants.Select(p => p.TeamId).Distinct().Count() < 2)
        {
            return;
        }

        // 70%: the whole team shares one 30% death roll. 30%: each member rolls on their own.
        var dying = new List<Player>();
        foreach (var team in participants.GroupBy(p => p.TeamId))
        {
            if (_random.NextDouble() < SharedFateChance)
            {
                if (_random.NextDouble() < SkirmishDeathChance)
                {
                    dying.AddRange(team);
                }
            }
            else
            {
                dying.AddRange(team.Where(_ => _random.NextDouble() < SkirmishDeathChance));
            }
        }

        // Someone always walks away from a skirmish.
        if (dying.Count == participants.Count)
        {
            dying.RemoveAt(_random.Next(dying.Count));
        }

        var droppedItems = new List<Item>();
        foreach (var player in dying)
        {
            player.State = PlayerState.Dead;
            droppedItems.AddRange(player.Backpack.DropAll());

            // Their equipped gear drops too. Their stash rows for it are deleted when the match ends (they're dead),
            // and whoever loots it keeps the same instance ID, so it can be inserted into their stash if they extract.
            droppedItems.AddRange(player.Loadout);
            player.Loadout.Clear();
        }

        var survivors = participants.Where(p => p.State == PlayerState.Alive).ToList();
        _logger.LogInformation(
            "[{MatchId}] Skirmish between {TeamCount} teams: {Killed} killed ({Dead}), {Survived} survived, {Dropped} items dropped",
            _matchId, teamIds.Count, dying.Count, string.Join(", ", dying.Select(p => p.Id)), survivors.Count, droppedItems.Count);

        // Best items first; each goes to a random survivor who wants it.
        // Dropped items keep their instance IDs: the same item changes hands, it isn't recreated.
        foreach (var item in droppedItems.OrderByDescending(GetGearScore))
        {
            var looters = survivors.Where(p => p.Backpack.WantsItem(item, _itemCatalog)).ToList();
            if (looters.Count == 0)
            {
                continue;
            }

            var looter = looters[_random.Next(looters.Count)];
            looter.Backpack.TryLoot(item, _itemCatalog);
            _logger.LogInformation(
                "[{MatchId}] Player {PlayerId} looted {ItemId} ({GearScore}), instance {InstanceId}",
                _matchId, looter.Id, item.ConfigId, GetGearScore(item), item.InstanceId);
        }
    }

    private void ScheduleExtractions()
    {
        foreach (var player in AllPlayers.Where(p => p.State == PlayerState.Alive))
        {
            // The 35% who fail stay behind and are lost when the match ends.
            if (_random.NextDouble() < ExtractChance)
            {
                Schedule(ExtractPhaseStart, ExtractPhaseEnd, () => Extract(player));
            }
        }
    }

    private void Extract(Player player)
    {
        if (player.State != PlayerState.Alive)
        {
            return;
        }

        player.State = PlayerState.Extracted;
        _logger.LogInformation("[{MatchId}] Player {PlayerId} extracted with {ItemCount} items", _matchId, player.Id, player.Backpack.Items.Count());
    }

    private void EndMatch()
    {
        // Anyone still in the raid when time runs out is lost, along with their backpack.
        foreach (var player in AllPlayers.Where(p => p.State == PlayerState.Alive))
        {
            player.State = PlayerState.Dead;
            player.Backpack.DropAll();
            _logger.LogInformation("[{MatchId}] Player {PlayerId} didn't extract in time and was lost", _matchId, player.Id);
        }

        foreach (var player in AllPlayers)
        {
            var items = player.Backpack.Items.ToList();
            _logger.LogInformation(
                "[{MatchId}] Result: player {PlayerId} (team {TeamId}) {State} with {ItemCount} items, gear score {GearScore}: {Items}",
                _matchId, player.Id, player.TeamId, player.State, items.Count,
                items.Sum(GetGearScore), string.Join(", ", items.Select(i => i.ConfigId)));
        }
    }

    private int GetGearScore(Item item) => _itemCatalog.Get(item.ConfigId).GearScore;
}
