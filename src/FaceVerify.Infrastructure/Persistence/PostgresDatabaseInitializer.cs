using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FaceVerify.Infrastructure.Persistence;

public sealed class PostgresDatabaseInitializer
{
    private const string AdvisoryLockSql = "SELECT pg_advisory_lock(hashtext('faceverify_schema_v1'))";
    private const string AdvisoryUnlockSql = "SELECT pg_advisory_unlock(hashtext('faceverify_schema_v1'))";

    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<PostgresDatabaseInitializer> _logger;

    public PostgresDatabaseInitializer(NpgsqlDataSource dataSource, ILogger<PostgresDatabaseInitializer> logger)
    {
        _dataSource = dataSource;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var lockCommand = new NpgsqlCommand(AdvisoryLockSql, connection))
        {
            await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var schema = ReadSchema();
            await using (var command = new NpgsqlCommand(schema, connection) { CommandTimeout = 60 })
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await EnsureAuditPartitionsAsync(connection, monthsAhead: 24, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("FaceVerify schema is up to date.");
        }
        finally
        {
            await using var unlockCommand = new NpgsqlCommand(AdvisoryUnlockSql, connection);
            await unlockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task EnsureAuditPartitionsAsync(
        NpgsqlConnection connection,
        int monthsAhead,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var start = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(-1);

        for (var offset = 0; offset <= monthsAhead; offset++)
        {
            var from = start.AddMonths(offset);
            var to = from.AddMonths(1);
            var name = $"audit_events_{from:yyyyMM}";
            var ddl =
                $"CREATE TABLE IF NOT EXISTS {name} PARTITION OF audit_events " +
                $"FOR VALUES FROM ('{from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}') " +
                $"TO ('{to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}');";

            try
            {
                await using var command = new NpgsqlCommand(ddl, connection);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (
                ex.SqlState is PostgresErrorCodes.DuplicateTable or PostgresErrorCodes.DuplicateObject)
            {
                // Partition already covered, or a concurrent pod created it first.
            }
        }
    }

    private static string ReadSchema()
    {
        var assembly = typeof(PostgresDatabaseInitializer).Assembly;
        using var stream = assembly.GetManifestResourceStream("FaceVerify.Infrastructure.Persistence.schema.sql")
            ?? throw new InvalidOperationException("Embedded schema.sql was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
