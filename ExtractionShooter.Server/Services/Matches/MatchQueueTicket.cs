namespace ExtractionShooter.Server.Services.Matches;

public record MatchQueueTicket(Guid Id, HashSet<string> UserIds, string MapId, DateTime JoinedAt, int LoadoutScore);