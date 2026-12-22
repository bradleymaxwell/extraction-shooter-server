namespace ExtractionShooter.Server.Infrastructure;

/// <summary>
/// The cost allocation tag that splits the bill: what running the project at scale costs (<see cref="Project"/>)
/// versus the monitoring, load testing and build pipeline around it. Activate the tag once in the Billing console (Cost allocation
/// tags) so Cost Explorer can filter on it.
/// </summary>
public static class CostScope
{
    public const string Key = "CostScope";
    public const string Project = "project";
    public const string Monitoring = "monitoring";
    public const string LoadTest = "loadtest";
    public const string Pipeline = "pipeline";
}
