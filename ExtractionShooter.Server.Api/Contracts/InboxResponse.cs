namespace ExtractionShooter.Server.Api.Contracts;

public record InboxResponse(IReadOnlyList<InboxResponse.InboxItem> Items)
{
    public record InboxItem(Guid InstanceId, string ConfigId);
}
