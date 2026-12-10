namespace ExtractionShooter.Server.Api.Contracts;

public record QueueRequest(HashSet<string> UserIds);