using FaceVerify.Core.Abstractions;
using Npgsql;

namespace FaceVerify.Infrastructure.Persistence;

public sealed class PostgresReadinessProbe : IReadinessProbe
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresReadinessProbe(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    public async Task<(bool Ready, string Detail)> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT 1", connection) { CommandTimeout = 2 };
            _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return (true, "postgres:ok");
        }
        catch (Exception ex)
        {
            return (false, $"postgres:{ex.GetType().Name}");
        }
    }
}

public sealed class InMemoryReadinessProbe : IReadinessProbe
{
    public Task<(bool Ready, string Detail)> CheckAsync(CancellationToken cancellationToken)
        => Task.FromResult((true, "in-memory:ok"));
}
