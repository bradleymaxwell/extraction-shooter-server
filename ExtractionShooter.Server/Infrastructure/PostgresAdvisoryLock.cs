using Dapper;
using Npgsql;

namespace ExtractionShooter.Server.Infrastructure;

/// <summary>
/// A transaction-scoped Postgres advisory lock. It's held on its own connection until disposed, and Postgres also
/// releases it if the connection drops, so a crashed instance can't leave it held.
/// </summary>
public sealed class PostgresAdvisoryLock : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private PostgresAdvisoryLock(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    /// <summary>Returns the lock, or null straight away if someone else holds it.</summary>
    public static async Task<PostgresAdvisoryLock?> TryAcquireAsync(NpgsqlDataSource dataSource, long key, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var acquired = await connection.ExecuteScalarAsync<bool>(
                new CommandDefinition("SELECT pg_try_advisory_xact_lock(@Key)", new { Key = key }, transaction, cancellationToken: cancellationToken));
            if (acquired)
            {
                return new PostgresAdvisoryLock(connection, transaction);
            }

            await transaction.DisposeAsync();
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        // Ending the transaction releases the lock.
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
