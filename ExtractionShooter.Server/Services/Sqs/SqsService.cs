using System.Collections.Concurrent;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace ExtractionShooter.Server.Services.Sqs;

public class SqsService
{
    private const int MaxMessagesPerBatch = 10;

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
    /// Sends the messages in batches of 10 (the SQS maximum), all batches at once. Returns the messages SQS didn't
    /// accept, including whole batches whose request failed; the rest were sent. Failures are logged as one error
    /// for the whole call, not one per batch, so an SQS outage doesn't flood the logs.
    /// </summary>
    public async Task<IReadOnlyList<T>> SendMessageBatchAsync<T>(IReadOnlyList<T> messages, CancellationToken cancellationToken = default)
        where T : SqsMessage
    {
        var batches = messages
            .GroupBy(m => m.QueueName)
            .SelectMany(queue => queue.Chunk(MaxMessagesPerBatch).Select(batch => (QueueName: queue.Key, Messages: batch)))
            .ToList();

        var results = await Task.WhenAll(batches.Select(batch => SendBatchAsync(batch.QueueName, batch.Messages, cancellationToken)));
        var failed = results.SelectMany(r => r.Failed).ToList();
        if (failed.Count > 0)
        {
            // Each distinct reason with how many messages it failed, e.g. "HttpRequestException: Connection refused x120".
            var reasons = results
                .SelectMany(r => r.Reasons)
                .GroupBy(reason => reason.Text)
                .Select(group => $"{group.Key} x{group.Sum(reason => reason.MessageCount)}");
            _logger.LogError(
                results.Select(r => r.Exception).FirstOrDefault(ex => ex is not null),
                "Failed to send {FailedCount} of {MessageCount} messages ({FailedBatchCount} of {BatchCount} batches) to queue {QueueNames}: {Reasons}",
                failed.Count,
                messages.Count,
                results.Count(r => r.Failed.Count > 0),
                batches.Count,
                string.Join(", ", failed.Select(m => m.QueueName).Distinct()),
                string.Join("; ", reasons));
        }

        return failed;
    }

    private async Task<BatchResult<T>> SendBatchAsync<T>(string queueName, T[] messages, CancellationToken cancellationToken)
        where T : SqsMessage
    {
        try
        {
            var request = new SendMessageBatchRequest
            {
                QueueUrl = await GetQueueUrlAsync(queueName, cancellationToken),
                // Entry IDs only need to be unique within the batch; the index maps failures back to messages.
                Entries = messages
                    .Select((message, index) => new SendMessageBatchRequestEntry(index.ToString(), JsonConvert.SerializeObject(message)))
                    .ToList()
            };

            var response = await _client.SendMessageBatchAsync(request, cancellationToken);
            var rejected = response.Failed ?? [];
            return new BatchResult<T>(
                rejected.Select(entry => messages[int.Parse(entry.Id)]).ToList(),
                rejected.Select(entry => new FailureReason($"{entry.Code}: {entry.Message}", 1)).ToList(),
                null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new BatchResult<T>(messages, [new FailureReason($"{ex.GetType().Name}: {ex.Message}", messages.Length)], ex);
        }
    }

    private record FailureReason(string Text, int MessageCount);

    private record BatchResult<T>(IReadOnlyList<T> Failed, IReadOnlyList<FailureReason> Reasons, Exception? Exception);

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
