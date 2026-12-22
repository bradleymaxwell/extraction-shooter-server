using Amazon.CDK;
using Amazon.CDK.AWS.CloudWatch;
using Constructs;
using ExtractionShooter.Server.Services.Matches;
using ExtractionShooter.Server.Services.Metrics;

namespace ExtractionShooter.Server.Infrastructure;

/// <summary>
/// The load test dashboard. Never torn down: it has no references to the other stacks, and finds each run's
/// resources by name, so it shows any run, past or present, by picking its time range. CloudWatch keeps the metrics
/// after the resources are deleted (1-minute data for 15 days, 5-minute for 63 days, hourly for 15 months).
/// </summary>
public class MonitoringStack : Stack
{
    private const int Period = 60;

    // The ALB's metric dimension (app/extraction-shooter-api/<id>) changes with every deploy, so its metrics are
    // found by search. Only one run's ALB has data at a time, so the series are combined into one line.
    private const string AlbSearch = "{AWS/ApplicationELB,LoadBalancer} extraction-shooter-api";

    public MonitoringStack(Construct scope, string id, StackProps props) : base(scope, id, props)
    {
        var requests = Search("RequestCount", "Sum", "Requests");
        var targetErrors = Search("HTTPCode_Target_5XX_Count", "Sum", "5xx from the Api");
        var loadBalancerErrors = Search("HTTPCode_ELB_5XX_Count", "Sum", "5xx from the ALB (no healthy Api, timeouts)");
        var errors = new MathExpression(new MathExpressionProps
        {
            Expression = "FILL(target5xx, 0) + FILL(alb5xx, 0)",
            UsingMetrics = new Dictionary<string, IMetric> { ["target5xx"] = targetErrors, ["alb5xx"] = loadBalancerErrors },
            Label = "5xx",
            Period = Duration.Seconds(Period)
        });

        var queueTime = new Metric(new MetricProps
        {
            Namespace = MetricsService.Namespace,
            MetricName = MetricsService.QueueTimeMetric,
            Period = Duration.Seconds(Period)
        });

        var matchesSimulated = new Metric(new MetricProps
        {
            Namespace = MetricsService.Namespace,
            MetricName = MetricsService.MatchesSimulatedMetric,
            Statistic = "Sum",
            Label = "Matches",
            Period = Duration.Seconds(Period)
        });

        var dashboard = new Dashboard(this, "Dashboard", new DashboardProps
        {
            DashboardName = "extraction-shooter-loadtest",
            DefaultInterval = Duration.Hours(3)
        });

        // Whole-time-range figures: set the dashboard's time range to the run.
        dashboard.AddWidgets(
            new SingleValueWidget(new SingleValueWidgetProps
            {
                Title = "Api requests (time range total)",
                Metrics = [Running(requests, "requests", "Requests")],
                Width = 5
            }),
            new SingleValueWidget(new SingleValueWidgetProps
            {
                Title = "5xx (time range total)",
                Metrics = [Running(errors, "errors", "5xx responses")],
                Width = 4
            }),
            new SingleValueWidget(new SingleValueWidgetProps
            {
                Title = "5xx rate % (time range)",
                Metrics =
                [
                    new MathExpression(new MathExpressionProps
                    {
                        Expression = "100 * RUNNING_SUM(errors) / RUNNING_SUM(requests)",
                        UsingMetrics = new Dictionary<string, IMetric> { ["errors"] = errors, ["requests"] = requests },
                        Label = "5xx rate %",
                        Period = Duration.Seconds(Period)
                    })
                ],
                Width = 5
            }),
            new SingleValueWidget(new SingleValueWidgetProps
            {
                Title = "Queue time, seconds (time range)",
                Metrics =
                [
                    queueTime.With(new MetricOptions { Statistic = "p95", Label = "p95" }),
                    queueTime.With(new MetricOptions { Statistic = "p99", Label = "p99" })
                ],
                SetPeriodToTimeRange = true,
                Width = 5
            }),
            new SingleValueWidget(new SingleValueWidgetProps
            {
                Title = "Matches simulated (time range total)",
                Metrics = [matchesSimulated],
                SetPeriodToTimeRange = true,
                FullPrecision = true,
                Width = 5
            }));

        // Per minute.
        dashboard.AddWidgets(
            new GraphWidget(new GraphWidgetProps
            {
                Title = "Api requests per minute",
                Left = [requests],
                LeftYAxis = new YAxisProps { Min = 0, ShowUnits = false },
                Width = 12
            }),
            new GraphWidget(new GraphWidgetProps
            {
                Title = "Api request latency, ms (ALB to Api and back)",
                Left =
                [
                    Milliseconds(Search("TargetResponseTime", "p95", "p95"), "p95"),
                    Milliseconds(Search("TargetResponseTime", "p99", "p99"), "p99")
                ],
                LeftYAxis = new YAxisProps { Min = 0, ShowUnits = false },
                Width = 12
            }));
        dashboard.AddWidgets(
            new GraphWidget(new GraphWidgetProps
            {
                Title = "5xx per minute",
                Left = [targetErrors, loadBalancerErrors],
                LeftYAxis = new YAxisProps { Min = 0, ShowUnits = false },
                Width = 12
            }),
            new GraphWidget(new GraphWidgetProps
            {
                Title = "Queue time, seconds (matched parties)",
                Left =
                [
                    queueTime.With(new MetricOptions { Statistic = "p50", Label = "p50" }),
                    queueTime.With(new MetricOptions { Statistic = "p95", Label = "p95" }),
                    queueTime.With(new MetricOptions { Statistic = "p99", Label = "p99" })
                ],
                LeftYAxis = new YAxisProps { Min = 0, ShowUnits = false },
                Width = 12
            }));

        // Capacity: what runs out first, and what the scaling did about it.
        dashboard.AddWidgets(
            Graph("Matches simulated per minute", 12, matchesSimulated),
            Graph("CPU, %", 12,
                Named("AWS/EC2", "CPUUtilization", "AutoScalingGroupName", "extraction-shooter-api", "Api (average)"),
                Named("AWS/EC2", "CPUUtilization", "AutoScalingGroupName", "extraction-shooter-gamehost", "GameHost (average)"),
                Named("AWS/RDS", "CPUUtilization", "DBInstanceIdentifier", "extraction-shooter-postgres", "Database")));
        dashboard.AddWidgets(
            Graph("Instances in service", 8,
                Named("AWS/AutoScaling", "GroupInServiceInstances", "AutoScalingGroupName", "extraction-shooter-api", "Api"),
                Named("AWS/AutoScaling", "GroupInServiceInstances", "AutoScalingGroupName", "extraction-shooter-gamehost", "GameHost")),
            Graph("Database connections", 8,
                Named("AWS/RDS", "DatabaseConnections", "DBInstanceIdentifier", "extraction-shooter-postgres", "Connections")),
            Graph("Matches waiting for a GameHost (SQS)", 8,
                Named("AWS/SQS", "ApproximateNumberOfMessagesVisible", "QueueName", CreateMatchMessage.Queue, "Waiting", "Maximum"),
                Named("AWS/SQS", "ApproximateNumberOfMessagesVisible", "QueueName", $"{CreateMatchMessage.Queue}-dlq", "Failed (dead-letter)", "Maximum")));

        dashboard.AddWidgets(new TextWidget(new TextWidgetProps
        {
            Markdown = """
                ### Notes
                **5xx:** the ALB only publishes 5xx counts in minutes that had one, so no data there means none.
                **Latency** is the ALB's `TargetResponseTime`: from the ALB sending a request to the Api until the response, so no internet time. k6's own summary has the client-side view.
                **Queue time** is per matched party, recorded by the Api's queue worker. Parties that timed out (30s) aren't in it.
                **Matches simulated** are counted by the GameHosts once a match has been played to the end and its results saved.
                **Cost:** Cost Explorer, filtered to the cost allocation tag `CostScope` = `project` (excludes monitoring and the k6 host), daily. Costs show up about a day later. See the infrastructure README.
                """,
            Width = 24,
            Height = 6
        }));
    }

    /// <summary>A graph of one or more lines, from zero.</summary>
    private static GraphWidget Graph(string title, int width, params IMetric[] metrics) => new(new GraphWidgetProps
    {
        Title = title,
        Left = metrics,
        LeftYAxis = new YAxisProps { Min = 0, ShowUnits = false },
        Width = width
    });

    /// <summary>A metric of a resource whose name is the same on every deploy.</summary>
    private static Metric Named(string ns, string metricName, string dimension, string name, string label, string statistic = "Average") =>
        new(new MetricProps
        {
            Namespace = ns,
            MetricName = metricName,
            DimensionsMap = new Dictionary<string, string> { [dimension] = name },
            Label = label,
            Statistic = statistic,
            Period = Duration.Seconds(Period)
        });

    /// <summary>One ALB metric, all runs' series combined into one line.</summary>
    private static MathExpression Search(string metricName, string statistic, string label)
    {
        var combine = statistic.StartsWith('p') ? "MAX" : "SUM";
        return new MathExpression(new MathExpressionProps
        {
            Expression = $"{combine}(SEARCH('{AlbSearch} MetricName=\"{metricName}\"', '{statistic}', {Period}))",
            UsingMetrics = new Dictionary<string, IMetric>(),
            Label = label,
            Period = Duration.Seconds(Period)
        });
    }

    private static MathExpression Running(IMetric metric, string id, string label) => new(new MathExpressionProps
    {
        Expression = $"RUNNING_SUM({id})",
        UsingMetrics = new Dictionary<string, IMetric> { [id] = metric },
        Label = label,
        Period = Duration.Seconds(Period)
    });

    private static MathExpression Milliseconds(IMetric seconds, string label) => new(new MathExpressionProps
    {
        // Metric ids must be unique within a graph, so each line's input gets its own.
        Expression = $"1000 * seconds_{label}",
        UsingMetrics = new Dictionary<string, IMetric> { [$"seconds_{label}"] = seconds },
        Label = label,
        Period = Duration.Seconds(Period)
    });
}
