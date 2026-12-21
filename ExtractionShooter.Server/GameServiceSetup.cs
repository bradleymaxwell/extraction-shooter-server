using Amazon.CloudWatch;
using Amazon.RDS.Util;
using Amazon.Runtime;
using Amazon.SQS;
using ExtractionShooter.Server.Infrastructure;
using ExtractionShooter.Server.Services.Inbox;
using ExtractionShooter.Server.Services.Matches;
using ExtractionShooter.Server.Services.Metrics;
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

            var builder = new NpgsqlDataSourceBuilder(connectionString);
            if (configuration.GetValue<bool>("Postgres:UseIamAuthentication"))
            {
                // RDS IAM authentication: no stored password. The connection string names the host, port, database and
                // user, and each new connection logs in with a 15-minute token signed with the instance role's
                // temporary credentials (the SDK's default chain, which on EC2 also supplies the region). Tokens
                // only matter when a connection opens: pooled connections stay open after theirs expires.
                builder.UsePeriodicPasswordProvider(
                    async (settings, _) => await RDSAuthTokenGenerator.GenerateAuthTokenAsync(
                        settings.Host!, settings.Port, settings.Username!),
                    successRefreshInterval: TimeSpan.FromMinutes(10),
                    failureRefreshInterval: TimeSpan.FromSeconds(10));
            }

            return builder.Build();
        });

        services.AddSingleton<DatabaseTransactionFactory>();

        services.AddSqsServices(configuration);

        // Custom metrics: the client uses the default credential and region chain, and is only called when
        // Metrics:Enabled is true.
        services.AddSingleton<IAmazonCloudWatch>(_ => new AmazonCloudWatchClient());
        services.AddSingleton<MetricsService>();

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
