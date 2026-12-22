using System.Collections.Concurrent;
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ExtractionShooter.Server.Services.Metrics;

/// <summary>
/// Custom CloudWatch metrics. Recording only buffers in memory; <see cref="FlushAsync"/> sends what's buffered, so the
/// queue tick never waits on CloudWatch. Off unless <c>Metrics:Enabled</c> is true (local dev has no CloudWatch).
/// </summary>
public class MetricsService
{
    /// <summary>The CloudWatch namespace for the custom metrics; the monitoring stack's dashboard reads from it.</summary>
    public const string Namespace = "ExtractionShooter";

    /// <summary>How long each matched ticket (one party) waited between queueing and being matched, in seconds.</summary>
    public const string QueueTimeMetric = "QueueTime";

    /// <summary>Matches played to the end with their results saved; crashed matches aren't counted.</summary>
    public const string MatchesSimulatedMetric = "MatchesSimulated";

    // PutMetricData limits: 150 distinct values per datum, 1,000 datums per request.
    private const int MaxValuesPerDatum = 150;
    private const int MaxDatumsPerRequest = 1000;

    private readonly IAmazonCloudWatch _cloudWatch;
    private readonly ILogger<MetricsService> _logger;
    private readonly bool _enabled;
    private readonly ConcurrentQueue<double> _queueTimes = new();
    private int _matchesSimulated;

    public MetricsService(IAmazonCloudWatch cloudWatch, IConfiguration configuration, ILogger<MetricsService> logger)
    {
        _cloudWatch = cloudWatch;
        _logger = logger;
        _enabled = configuration.GetValue<bool>("Metrics:Enabled");
    }

    public void RecordQueueTimes(IEnumerable<TimeSpan> queueTimes)
    {
        if (!_enabled)
        {
            return;
        }

        foreach (var queueTime in queueTimes)
        {
            _queueTimes.Enqueue(queueTime.TotalSeconds);
        }
    }

    public void RecordMatchSimulated()
    {
        if (_enabled)
        {
            Interlocked.Increment(ref _matchesSimulated);
        }
    }

    /// <summary>
    /// Sends the buffered values, timestamped now. Values are rounded to the millisecond and sent as value/count pairs,
    /// which keeps requests small and still lets CloudWatch compute percentiles. Values that fail to send are dropped
    /// and logged: a gap in the metric is better than an unbounded buffer.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        var values = new List<double>();
        while (_queueTimes.TryDequeue(out var value))
        {
            values.Add(value);
        }

        var timestamp = DateTime.UtcNow;
        var datums = values
            .GroupBy(v => Math.Round(v, 3))
            .Select(g => (Value: g.Key, Count: (double)g.Count()))
            .Chunk(MaxValuesPerDatum)
            .Select(chunk => new MetricDatum
            {
                MetricName = QueueTimeMetric,
                Unit = StandardUnit.Seconds,
                Timestamp = timestamp,
                Values = chunk.Select(c => c.Value).ToList(),
                Counts = chunk.Select(c => c.Count).ToList()
            })
            .ToList();

        var matchesSimulated = Interlocked.Exchange(ref _matchesSimulated, 0);
        if (matchesSimulated > 0)
        {
            datums.Add(new MetricDatum
            {
                MetricName = MatchesSimulatedMetric,
                Unit = StandardUnit.Count,
                Timestamp = timestamp,
                Value = matchesSimulated
            });
        }

        foreach (var request in datums.Chunk(MaxDatumsPerRequest))
        {
            try
            {
                await _cloudWatch.PutMetricDataAsync(
                    new PutMetricDataRequest { Namespace = Namespace, MetricData = request.ToList() },
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to send {Count} metric datums to CloudWatch", request.Length);
            }
        }
    }
}
