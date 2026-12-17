using Npgsql;

namespace ExtractionShooter.Server.Infrastructure;

/// <summary>
/// One database transaction shared by several repository calls. A service begins it (via
/// <see cref="DatabaseTransactionFactory"/>), passes it to the repository methods that should be part of it, and
/// commits. Disposing without committing rolls everything back.
/// </summary>
public sealed class DatabaseTransaction : IAsyncDisposable
{
    private DatabaseTransaction(NpgsqlConnection connection, NpgsqlTransaction npgsqlTransaction)
    {
        Connection = connection;
        NpgsqlTransaction = npgsqlTransaction;
    }

    // Only repositories (same assembly) touch these; services just pass the transaction along.
    internal NpgsqlConnection Connection { get; }
    internal NpgsqlTransaction NpgsqlTransaction { get; }

    internal static async Task<DatabaseTransaction> BeginAsync(NpgsqlDataSource dataSource)
    {
        var connection = await dataSource.OpenConnectionAsync();
        try
        {
            var npgsqlTransaction = await connection.BeginTransactionAsync();
            return new DatabaseTransaction(connection, npgsqlTransaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task CommitAsync()
    {
        await NpgsqlTransaction.CommitAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await NpgsqlTransaction.DisposeAsync();
        await Connection.DisposeAsync();
    }
}

public class DatabaseTransactionFactory
{
    private readonly NpgsqlDataSource _dataSource;

    public DatabaseTransactionFactory(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<DatabaseTransaction> BeginAsync()
    {
        return await DatabaseTransaction.BeginAsync(_dataSource);
    }
}
