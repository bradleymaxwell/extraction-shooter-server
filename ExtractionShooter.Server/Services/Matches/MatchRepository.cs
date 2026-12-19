using Dapper;
using ExtractionShooter.Server.Infrastructure;
using Npgsql;

namespace ExtractionShooter.Server.Services.Matches;

public class MatchRepository
{
    // Advisory lock key for processing the match queue; any fixed number that nothing else uses.
    private const long QueueProcessingLockKey = 7_301_001;

    private const string SelectTickets = """
        SELECT t.id AS Id, t.map_id AS MapId, t.joined_at AS JoinedAt, t.loadout_score AS LoadoutScore,
               array_agg(p.user_id) AS UserIds
        FROM match_tickets t
        JOIN match_ticket_players p ON p.ticket_id = t.id
        """;

    private readonly NpgsqlDataSource _dataSource;

    public MatchRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    /// <summary>
    /// Adds the ticket and its players. Returns false if any player is already on a ticket (queued or in a match),
    /// which the match_ticket_players primary key enforces.
    /// </summary>
    public async Task<bool> TryAddTicketToQueueAsync(MatchQueueTicket ticket)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO match_tickets (id, map_id, joined_at, loadout_score)
                VALUES (@Id, @MapId, @JoinedAt, @LoadoutScore)
                """,
                new { ticket.Id, ticket.MapId, ticket.JoinedAt, ticket.LoadoutScore },
                transaction);
            await connection.ExecuteAsync(
                "INSERT INTO match_ticket_players (user_id, ticket_id) SELECT unnest(@UserIds), @TicketId",
                new { UserIds = ticket.UserIds.ToArray(), TicketId = ticket.Id },
                transaction);
            await transaction.CommitAsync();
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    /// <summary>Idle if the player has no ticket, Queued if their ticket isn't matched yet, otherwise InMatch.</summary>
    public async Task<MatchStatus> GetPlayerStatusAsync(string userId)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        // No row: no ticket. Otherwise whether the ticket has been matched.
        var isMatched = await connection.QuerySingleOrDefaultAsync<bool?>(
            """
            SELECT t.match_id IS NOT NULL
            FROM match_ticket_players p
            JOIN match_tickets t ON t.id = p.ticket_id
            WHERE p.user_id = @UserId
            """,
            new { UserId = userId });

        return isMatched switch
        {
            null => MatchStatus.Idle,
            false => MatchStatus.Queued,
            true => MatchStatus.InMatch
        };
    }

    /// <summary>True if the player is on a ticket, i.e. queued or in a match.</summary>
    public static async Task<bool> IsPlayerMatchLockedAsync(string userId, DatabaseTransaction transaction)
    {
        return await transaction.Connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM match_ticket_players WHERE user_id = @UserId)",
            new { UserId = userId },
            transaction.NpgsqlTransaction);
    }

    /// <summary>
    /// Takes the queue-processing lock so only one API instance processes the queue per tick. Returns null if another
    /// instance has it. Dispose the result to release it.
    /// </summary>
    public async Task<PostgresAdvisoryLock?> TryLockQueueProcessingAsync(CancellationToken cancellationToken)
    {
        return await PostgresAdvisoryLock.TryAcquireAsync(_dataSource, QueueProcessingLockKey, cancellationToken);
    }

    public async Task<IReadOnlyList<MatchQueueTicket>> GetOldestTicketsFromQueueAsync(string mapId, int amount)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        var rows = await connection.QueryAsync<TicketRow>(
            $"""
            {SelectTickets}
            WHERE t.map_id = @MapId AND t.match_id IS NULL
            GROUP BY t.id
            ORDER BY t.joined_at
            LIMIT @Amount
            """,
            new { MapId = mapId, Amount = amount });
        return rows.Select(r => r.ToTicket()).ToList();
    }

    public async Task<IReadOnlyList<MatchQueueTicket>> GetTicketsWithinLoadoutScoreRangeAsync(string mapId, int minScore, int maxScore, int limit)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        var rows = await connection.QueryAsync<TicketRow>(
            $"""
            {SelectTickets}
            WHERE t.map_id = @MapId AND t.match_id IS NULL AND t.loadout_score BETWEEN @MinScore AND @MaxScore
            GROUP BY t.id
            ORDER BY t.loadout_score
            LIMIT @Limit
            """,
            new { MapId = mapId, MinScore = minScore, MaxScore = maxScore, Limit = limit });
        return rows.Select(r => r.ToTicket()).ToList();
    }

    /// <summary>Takes the tickets out of the queue. Their players stay unable to queue until the tickets are deleted.</summary>
    public async Task MarkTicketsMatchedAsync(IEnumerable<Guid> ticketIds, Guid matchId)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await connection.ExecuteAsync(
            "UPDATE match_tickets SET match_id = @MatchId, matched_at = now() WHERE id = ANY(@TicketIds)",
            new { MatchId = matchId, TicketIds = ticketIds.ToArray() });
    }

    /// <summary>Deletes the tickets and their players, so those players can queue again.</summary>
    public async Task DeleteTicketsAsync(IEnumerable<Guid> ticketIds)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await connection.ExecuteAsync(
            "DELETE FROM match_tickets WHERE id = ANY(@TicketIds)",
            new { TicketIds = ticketIds.ToArray() });
    }

    /// <summary>
    /// Safety net for matches whose GameHost never deleted the tickets (e.g. it crashed): frees the players once the
    /// match has been running for longer than <paramref name="maxAge"/>.
    /// </summary>
    public async Task<int> DeleteStaleMatchedTicketsAsync(TimeSpan maxAge)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        return await connection.ExecuteAsync(
            "DELETE FROM match_tickets WHERE matched_at < now() - @MaxAge",
            new { MaxAge = maxAge });
    }

    private class TicketRow
    {
        public Guid Id { get; set; }
        public string MapId { get; set; } = "";
        public DateTime JoinedAt { get; set; }
        public int LoadoutScore { get; set; }
        public string[] UserIds { get; set; } = [];

        public MatchQueueTicket ToTicket() => new(Id, UserIds.ToHashSet(), MapId, JoinedAt, LoadoutScore);
    }
}
