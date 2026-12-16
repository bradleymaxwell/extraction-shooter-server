using ExtractionShooter.Server.GameHost.Matches;
using ExtractionShooter.Server.Services.Matches;
using ExtractionShooter.Server.Services.Sqs;

namespace ExtractionShooter.Server.GameHost.Workers;

/// <summary>
/// Pulls create-match messages off SQS and starts a match simulation for each one. Every instance in the
/// fleet runs one of these; the fleet scales on queue depth / age rather than each host capping itself.
/// </summary>
public class CreateMatchMessageConsumer : BackgroundService
{
    private const int MaxMessagesPerReceive = 10; // SQS maximum
    private static readonly TimeSpan LongPollWait = TimeSpan.FromSeconds(20);
    // Only needs to cover the time to kick off the simulations in a batch, not the match itself.
    private static readonly TimeSpan VisibilityTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(5);

    private readonly SqsService _sqsService;
    private readonly MatchHost _matchHost;
    private readonly ILogger<CreateMatchMessageConsumer> _logger;

    public CreateMatchMessageConsumer(SqsService sqsService, MatchHost matchHost, ILogger<CreateMatchMessageConsumer> logger)
    {
        _sqsService = sqsService;
        _matchHost = matchHost;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("CreateMatchMessageConsumer starting.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var messages = await _sqsService.ReceiveMessagesAsync<CreateMatchMessage>(
                    CreateMatchMessage.Queue,
                    MaxMessagesPerReceive,
                    LongPollWait,
                    VisibilityTimeout,
                    stoppingToken);

                foreach (var message in messages)
                {
                    await HandleMessageAsync(message, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error receiving from the {QueueName} queue", CreateMatchMessage.Queue);
                await Task.Delay(ErrorBackoff, stoppingToken);
            }
        }

        _logger.LogInformation("CreateMatchMessageConsumer stopping.");
    }

    private async Task HandleMessageAsync(ReceivedSqsMessage<CreateMatchMessage> message, CancellationToken stoppingToken)
    {
        try
        {
            // Fire and forget: the simulation runs in the background while we keep consuming.
            _ = Task.Run(() => _matchHost.RunMatchSimulationAsync(message.Body), stoppingToken);
            await _sqsService.DeleteMessageAsync(message.QueueName, message.ReceiptHandle, stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            // Not deleted: the message reappears after the visibility timeout and is retried,
            // then moves to the dead-letter queue if it keeps failing.
            _logger.LogError(ex, "Failed to start match {MatchId} from message {MessageId}", message.Body.MatchId, message.MessageId);
        }
    }
}
