using Amazon.Runtime;
using Amazon.SQS;
using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Inbox;
using ExtractionShooter.Server.Services.Matches;
using ExtractionShooter.Server.Services.Sqs;
using ExtractionShooter.Server.Services.Stash;
using ExtractionShooter.Server.Services.Users;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace ExtractionShooter.Server;

public static class GameServiceSetup
{
    public static void AddGameServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(_ =>
        {
            var connectionString = configuration.GetConnectionString("Postgres");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("Postgres connection string is not configured.");
            }

            return NpgsqlDataSource.Create(connectionString);
        });

        services.AddSingleton<DatabaseTransactionFactory>();

        services.AddSqsServices(configuration);

        services.AddSingleton<ItemCatalog>();
        services.AddSingleton<StashService>();
        services.AddSingleton<StashRepository>();
        services.AddSingleton<InboxService>();
        services.AddSingleton<InboxRepository>();
        services.AddSingleton<MatchService>();
        services.AddSingleton<MatchRepository>();
        services.AddSingleton<UserService>();
    }

    /// <summary>
    /// Registers only the SQS client and <see cref="SqsService"/>. Called by <see cref="AddGameServices"/>.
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
