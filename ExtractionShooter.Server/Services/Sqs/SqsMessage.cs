using Newtonsoft.Json;

namespace ExtractionShooter.Server.Services.Sqs;

public abstract record SqsMessage
{
    /// <summary>The name of the SQS queue this message is sent to.</summary>
    [JsonIgnore]
    public abstract string QueueName { get; }
}
