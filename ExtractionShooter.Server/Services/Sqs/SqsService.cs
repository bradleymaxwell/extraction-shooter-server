using System.Collections.Concurrent;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace ExtractionShooter.Server.Services.Sqs;

public class SqsService
{
    private readonly IAmazonSQS _client;
    private readonly ILogger<SqsService> _logger;
    private readonly ConcurrentDictionary<string, string> _queueUrlsByName = new();

    public SqsService(IAmazonSQS client, ILogger<SqsService> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task SendMessageAsync(SqsMessage message, CancellationToken cancellationToken = default)
    {
        var request = new SendMessageRequest
        {
            QueueUrl = await GetQueueUrlAsync(message.QueueName, cancellationToken),
            MessageBody = JsonConvert.SerializeObject(message)
        };

        await _client.SendMessageAsync(request, cancellationToken);
    }

    /// <summary>
    /// Long-polls a queue for up to <paramref name="maxMessages"/> messages (SQS caps this at 10).
    /// Received messages stay invisible to other consumers for <paramref name="visibilityTimeout"/>;
    /// call <see cref="DeleteMessageAsync"/> once handled.
    /// Bodies that can't be deserialized are logged and skipped, so they are redelivered and end up in the
    /// queue's dead-letter queue once its maxReceiveCount is reached.
    /// </summary>
    public async Task<IReadOnlyList<ReceivedSqsMessage<T>>> ReceiveMessagesAsync<T>(
        string queueName,
        int maxMessages,
        TimeSpan waitTime,
        TimeSpan visibilityTimeout,
        CancellationToken cancellationToken = default) where T : SqsMessage
    {
        var request = new ReceiveMessageRequest
        {
            QueueUrl = await GetQueueUrlAsync(queueName, cancellationToken),
            MaxNumberOfMessages = Math.Clamp(maxMessages, 1, 10),
            WaitTimeSeconds = (int)Math.Clamp(waitTime.TotalSeconds, 0, 20),
            VisibilityTimeout = (int)visibilityTimeout.TotalSeconds
        };

        var response = await _client.ReceiveMessageAsync(request, cancellationToken);
        if (response.Messages is null || response.Messages.Count == 0)
        {
            return [];
        }

        var received = new List<ReceivedSqsMessage<T>>(response.Messages.Count);
        foreach (var message in response.Messages)
        {
            T? body = null;
            try
            {
                body = JsonConvert.DeserializeObject<T>(message.Body);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Failed to deserialize message {MessageId} from queue {QueueName}", message.MessageId, queueName);
            }

            if (body is null)
            {
                continue;
            }

            received.Add(new ReceivedSqsMessage<T>(body, message.MessageId, message.ReceiptHandle, queueName));
        }

        return received;
    }

    public async Task DeleteMessageAsync(string queueName, string receiptHandle, CancellationToken cancellationToken = default)
    {
        var queueUrl = await GetQueueUrlAsync(queueName, cancellationToken);
        await _client.DeleteMessageAsync(queueUrl, receiptHandle, cancellationToken);
    }

    private async ValueTask<string> GetQueueUrlAsync(string queueName, CancellationToken cancellationToken)
    {
        if (_queueUrlsByName.TryGetValue(queueName, out var cachedUrl))
        {
            return cachedUrl;
        }

        var response = await _client.GetQueueUrlAsync(queueName, cancellationToken);
        _queueUrlsByName[queueName] = response.QueueUrl;
        return response.QueueUrl;
    }
}

public record ReceivedSqsMessage<T>(T Body, string MessageId, string ReceiptHandle, string QueueName) where T : SqsMessage;
