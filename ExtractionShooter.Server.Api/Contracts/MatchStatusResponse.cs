namespace ExtractionShooter.Server.Api.Contracts;

/// <param name="Status">idle, queued or inMatch.</param>
public record MatchStatusResponse(string Status);
