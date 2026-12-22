using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Npgsql;

namespace ExtractionShooter.Server.Lambda.DatabaseSetup;

/// <summary>
/// Sets up a new RDS database, as the admin: the schema (init.sql) and the services' roles (roles.sql), both
/// embedded in this assembly. Invoked by the database stack's deploy: an exception fails the deploy, with its message in
/// the stack's events.
/// </summary>
public static class DatabaseSetupHandler
{
    /// <summary>
    /// Applies both scripts in one transaction, so a failure leaves the database empty and the deploy can be retried.
    /// Does nothing if these scripts were already applied. They only create, so if they've changed since, this throws:
    /// the database has to be recreated.
    /// </summary>
    public static async Task HandleAsync(Stream _)
    {
        var scripts = ReadScript("init.sql") + "\n" + ReadScript("roles.sql");
        var version = $"db scripts {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scripts)))}";

        await using var connection = new NpgsqlConnection(await GetConnectionStringAsync());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The applied version is kept as the database's comment.
        await using var read = new NpgsqlCommand(
            "SELECT shobj_description(oid, 'pg_database') FROM pg_database WHERE datname = current_database()",
            connection, transaction);
        var applied = await read.ExecuteScalarAsync() as string;
        if (applied == version)
        {
            Console.WriteLine("Already applied");
            return;
        }
        if (applied is not null && applied.StartsWith("db scripts "))
        {
            throw new InvalidOperationException(
                "init.sql or roles.sql changed since this database was set up. Destroy the environment and deploy it again.");
        }

        await using var apply = new NpgsqlCommand(scripts, connection, transaction);
        await apply.ExecuteNonQueryAsync();

        // COMMENT takes no parameters; the version is only hex and fixed text.
        await using var record = new NpgsqlCommand(
            $"COMMENT ON DATABASE \"{connection.Database}\" IS '{version}'", connection, transaction);
        await record.ExecuteNonQueryAsync();

        await transaction.CommitAsync();
        Console.WriteLine("Applied init.sql and roles.sql");
    }

    /// <summary>The admin login, from the secret RDS keeps it in.</summary>
    private static async Task<string> GetConnectionStringAsync()
    {
        using var secretsManager = new AmazonSecretsManagerClient();
        var response = await secretsManager.GetSecretValueAsync(new GetSecretValueRequest
        {
            SecretId = Environment.GetEnvironmentVariable("DATABASE_SECRET_ARN")
        });

        using var secret = JsonDocument.Parse(response.SecretString);
        var login = secret.RootElement;
        return new NpgsqlConnectionStringBuilder
        {
            Host = login.GetProperty("host").GetString(),
            Port = login.GetProperty("port").GetInt32(),
            Database = login.GetProperty("dbname").GetString(),
            Username = login.GetProperty("username").GetString(),
            Password = login.GetProperty("password").GetString(),
            SslMode = SslMode.Require,
            Pooling = false
        }.ConnectionString;
    }

    private static string ReadScript(string name)
    {
        using var stream = typeof(DatabaseSetupHandler).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} isn't embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
