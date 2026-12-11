using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace FaceVerify.Infrastructure.Audit;

/// <summary>
/// Bounded, asynchronous audit writer. Request threads only hash + enqueue; a background
/// task batches rows into PostgreSQL with binary COPY. Lifecycle/admin events are always
/// persisted; verification events can be sampled under sustained load.
/// </summary>
public sealed class PostgresAuditPipeline : IAuditSink, IHostedService, IAsyncDisposable
{
    private readonly Channel<AuditRow> _channel;
    private readonly NpgsqlDataSource _dataSource;
    private readonly AuditOptions _options;
    private readonly byte[] _hmacKey;
    private readonly ILogger<PostgresAuditPipeline> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;
    private long _dropped;
    private long _written;
    private bool _disposed;

    public PostgresAuditPipeline(
        NpgsqlDataSource dataSource,
        AuditOptions options,
        byte[] auditHmacKey,
        ILogger<PostgresAuditPipeline> logger)
    {
        _dataSource = dataSource;
        _options = options;
        _hmacKey = auditHmacKey;
        _logger = logger;
        _channel = Channel.CreateBounded<AuditRow>(new BoundedChannelOptions(options.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    public long DroppedCount => Interlocked.Read(ref _dropped);
    public long WrittenCount => Interlocked.Read(ref _written);

    public ValueTask<bool> WriteAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return ValueTask.FromResult(true);
        }

        var sampled = auditEvent.EventType is AuditEventTypes.Verification or AuditEventTypes.LivenessCheck;
        if (sampled && _options.VerificationSampleRate < 1.0 &&
            Random.Shared.NextDouble() >= _options.VerificationSampleRate)
        {
            return ValueTask.FromResult(true);
        }

        var row = BuildRow(auditEvent);
        if (!_channel.Writer.TryWrite(row))
        {
            var dropped = Interlocked.Increment(ref _dropped);
            if (dropped % 1000 == 1)
            {
                _logger.LogWarning("Audit queue is full; {Dropped} audit events have been dropped.", dropped);
            }

            return ValueTask.FromResult(false);
        }

        return ValueTask.FromResult(true);
    }

    private AuditRow BuildRow(AuditEvent e)
    {
        string metadataJson;
        if (e.Metadata is null || e.Metadata.Count == 0)
        {
            metadataJson = "{}";
        }
        else
        {
            var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in e.Metadata)
            {
                sorted[key] = value;
            }

            metadataJson = JsonSerializer.Serialize(sorted);
        }

        var externalIdHash = Hash(e.ExternalId is null ? null : $"{e.TenantId:N}|{e.ExternalId}");
        var clientIpHash = Hash(e.ClientIp);
        var userAgentHash = Hash(e.UserAgent);

        var canonical = string.Join(
            '|',
            e.TenantId?.ToString("N", CultureInfo.InvariantCulture) ?? string.Empty,
            e.EventType,
            e.Outcome,
            e.SubjectId?.ToString("N", CultureInfo.InvariantCulture) ?? string.Empty,
            externalIdHash is null ? string.Empty : Convert.ToHexString(externalIdHash),
            e.RequestId ?? string.Empty,
            clientIpHash is null ? string.Empty : Convert.ToHexString(clientIpHash),
            userAgentHash is null ? string.Empty : Convert.ToHexString(userAgentHash),
            e.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            metadataJson);

        var integrity = HMACSHA256.HashData(_hmacKey, Encoding.UTF8.GetBytes(canonical));

        return new AuditRow(
            e.TenantId,
            e.OccurredAt.ToUniversalTime(),
            e.EventType,
            e.Outcome,
            e.SubjectId,
            externalIdHash,
            e.RequestId,
            clientIpHash,
            userAgentHash,
            metadataJson,
            integrity);
    }

    private byte[]? Hash(string? value) =>
        value is null ? null : HMACSHA256.HashData(_hmacKey, Encoding.UTF8.GetBytes(value));

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(() => LoopAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _channel.Writer.TryComplete();
        if (_loop is not null)
        {
            var completed = await Task.WhenAny(_loop, Task.Delay(TimeSpan.FromSeconds(15), cancellationToken))
                .ConfigureAwait(false);
            if (completed != _loop)
            {
                _stopping.Cancel();
                _logger.LogWarning("Audit pipeline did not drain within the shutdown budget.");
            }
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        var batch = new List<AuditRow>(_options.BatchSize);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // WaitToReadAsync returns false when the writer completes and the channel is
                // empty, allowing a clean shutdown without a ChannelClosedException.
                if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                if (!_channel.Reader.TryRead(out var first))
                {
                    continue;
                }

                batch.Add(first);

                using var flushWindow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                flushWindow.CancelAfter(TimeSpan.FromMilliseconds(_options.FlushIntervalMs));
                try
                {
                    while (batch.Count < _options.BatchSize)
                    {
                        if (!await _channel.Reader.WaitToReadAsync(flushWindow.Token).ConfigureAwait(false))
                        {
                            break;
                        }

                        while (batch.Count < _options.BatchSize && _channel.Reader.TryRead(out var row))
                        {
                            batch.Add(row);
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Flush window elapsed.
                }

                await FlushAsync(batch, cancellationToken).ConfigureAwait(false);
                batch.Clear();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audit pipeline stopped unexpectedly.");
        }
        finally
        {
            while (_channel.Reader.TryRead(out var leftover))
            {
                batch.Add(leftover);
                if (batch.Count >= _options.BatchSize)
                {
                    await TryFlushAsync(batch).ConfigureAwait(false);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await TryFlushAsync(batch).ConfigureAwait(false);
            }
        }
    }

    private async Task FlushAsync(List<AuditRow> batch, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var importer = await connection.BeginBinaryImportAsync(
            "COPY audit_events (occurred_at, tenant_id, event_type, outcome, subject_id, external_id_hash, " +
            "request_id, client_ip_hash, user_agent_hash, metadata, integrity) FROM STDIN (FORMAT BINARY)",
            cancellationToken).ConfigureAwait(false);

        foreach (var row in batch)
        {
            await importer.StartRowAsync(cancellationToken).ConfigureAwait(false);
            await importer.WriteAsync(row.OccurredAt, NpgsqlDbType.TimestampTz, cancellationToken).ConfigureAwait(false);
            await WriteNullableAsync(importer, row.TenantId, NpgsqlDbType.Uuid, cancellationToken).ConfigureAwait(false);
            await importer.WriteAsync(row.EventType, NpgsqlDbType.Text, cancellationToken).ConfigureAwait(false);
            await importer.WriteAsync(row.Outcome, NpgsqlDbType.Text, cancellationToken).ConfigureAwait(false);
            await WriteNullableAsync(importer, row.SubjectId, NpgsqlDbType.Uuid, cancellationToken).ConfigureAwait(false);
            await WriteBytesAsync(importer, row.ExternalIdHash, cancellationToken).ConfigureAwait(false);
            await WriteTextAsync(importer, row.RequestId, cancellationToken).ConfigureAwait(false);
            await WriteBytesAsync(importer, row.ClientIpHash, cancellationToken).ConfigureAwait(false);
            await WriteBytesAsync(importer, row.UserAgentHash, cancellationToken).ConfigureAwait(false);
            await importer.WriteAsync(row.MetadataJson, NpgsqlDbType.Jsonb, cancellationToken).ConfigureAwait(false);
            await importer.WriteAsync(row.Integrity, NpgsqlDbType.Bytea, cancellationToken).ConfigureAwait(false);
        }

        await importer.CompleteAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref _written, batch.Count);
    }

    private async Task TryFlushAsync(List<AuditRow> batch)
    {
        try
        {
            await FlushAsync(batch, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.Add(ref _dropped, batch.Count);
            _logger.LogError(ex, "Dropping {Count} audit events after a write failure.", batch.Count);
        }
    }

    private static async Task WriteNullableAsync<T>(
        NpgsqlBinaryImporter importer,
        T? value,
        NpgsqlDbType type,
        CancellationToken cancellationToken) where T : struct
    {
        if (value is null)
        {
            await importer.WriteNullAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await importer.WriteAsync(value.Value, type, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WriteTextAsync(
        NpgsqlBinaryImporter importer,
        string? value,
        CancellationToken cancellationToken)
    {
        if (value is null)
        {
            await importer.WriteNullAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await importer.WriteAsync(value, NpgsqlDbType.Text, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WriteBytesAsync(
        NpgsqlBinaryImporter importer,
        byte[]? value,
        CancellationToken cancellationToken)
    {
        if (value is null)
        {
            await importer.WriteNullAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await importer.WriteAsync(value, NpgsqlDbType.Bytea, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _stopping.Dispose();
        CryptographicOperations.ZeroMemory(_hmacKey);
    }

    private sealed record AuditRow(
        Guid? TenantId,
        DateTimeOffset OccurredAt,
        string EventType,
        string Outcome,
        Guid? SubjectId,
        byte[]? ExternalIdHash,
        string? RequestId,
        byte[]? ClientIpHash,
        byte[]? UserAgentHash,
        string MetadataJson,
        byte[] Integrity);
}
