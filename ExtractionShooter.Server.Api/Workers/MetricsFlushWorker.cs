using ExtractionShooter.Server.Services.Metrics;

namespace ExtractionShooter.Server.Api.Workers;

/// <summary>
/// Sends the buffered custom metrics to CloudWatch once a minute (CloudWatch's standard resolution), and once more on
/// shutdown so a scale-in or Spot interruption doesn't lose the last minute. Does nothing when metrics are off.
/// </summary>
public class MetricsFlushWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly MetricsService _metricsService;

    public MetricsFlushWorker(MetricsService metricsService)
    {
        _metricsService = metricsService;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Interval, stoppingToken);
                await _metricsService.FlushAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down: flushed below.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await _metricsService.FlushAsync(cancellationToken);
    }
}
