using ExtractionShooter.Server.Services.Sqs;

namespace ExtractionShooter.Server.Services.Matches;

public record CreateMatchMessage(Guid MatchId, string MapId, IReadOnlyList<CreateMatchMessage.Team> Teams, DateTime CreatedAt) : SqsMessage
{
    public const string Queue = "create-match";

    public override string QueueName => Queue;

    public record Team(Guid TicketId, HashSet<string> UserIds);
}
