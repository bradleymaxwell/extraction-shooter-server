using Amazon.DynamoDBv2;
using Amazon.Runtime;
using Amazon.SQS;
using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Matches;
using ExtractionShooter.Server.Services.Sqs;
using ExtractionShooter.Server.Services.Stash;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace ExtractionShooter.Server;

public static class GameServiceSetup
{
    public static void AddGameServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IAmazonDynamoDB>(_ =>
        {
            var serviceUrl = configuration["DynamoDb:ServiceUrl"];
            if (string.IsNullOrWhiteSpace(serviceUrl))
            {
                throw new InvalidOperationException("DynamoDB service URL is not configured.");
            }

            var config = new AmazonDynamoDBConfig
            {
                ServiceURL = serviceUrl
            };

            return new AmazonDynamoDBClient(
                new BasicAWSCredentials("local", "local"),
                config);
        });

        services.AddSqsServices(configuration);

        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var connectionString = configuration["Redis:ConnectionString"];
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("Redis connection string is not configured.");
            }

            return ConnectionMultiplexer.Connect(connectionString);
        });

        services.AddSingleton<StashService>();
        services.AddSingleton<StashRepository>();
        services.AddSingleton<DynamoRepository>();
        services.AddSingleton<RedisRepository>();
        services.AddSingleton<MatchService>();
        services.AddSingleton<MatchRepository>();
    }

    /// <summary>
    /// Registers only the SQS client and <see cref="SqsService"/>. Used on its own by hosts (e.g. GameHost)
    /// that need messaging but not DynamoDB/Redis.
    /// </summary>
    public static void AddSqsServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IAmazonSQS>(_ =>
        {
            var serviceUrl = configuration["Sqs:ServiceUrl"];
            if (string.IsNullOrWhiteSpace(serviceUrl))
            {
                // No local endpoint configured: use real AWS with the default credential chain.
                return new AmazonSQSClient();
            }

            var config = new AmazonSQSConfig
            {
                ServiceURL = serviceUrl
            };

            return new AmazonSQSClient(
                new BasicAWSCredentials("local", "local"),
                config);
        });

        services.AddSingleton<SqsService>();
    }
}
