using Dapper;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Models;
using Npgsql;

namespace FaceVerify.Infrastructure.Persistence;

internal static class Sql
{
    public const int DefaultTimeoutSeconds = 5;

    public const string SubjectColumns = """
        id, tenant_id, external_id, display_name, embedding_dim, engine_id,
        transform_version, template_version, ciphertext, nonce, tag, quality,
        images_count, consent_at, consent_version, created_at, updated_at
        """;

    public const string SubjectMetadataColumns = """
        id, external_id, display_name, engine_id, template_version, images_count,
        quality, consent_at, consent_version, created_at, updated_at
        """;
}

public sealed class PostgresSubjectRepository : ISubjectRepository
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly int _timeout;

    public PostgresSubjectRepository(NpgsqlDataSource dataSource, int commandTimeoutSeconds)
    {
        _dataSource = dataSource;
        _timeout = commandTimeoutSeconds;
    }

    public async Task<SubjectRecord?> GetAsync(Guid tenantId, string externalId, CancellationToken cancellationToken)
    {
        const string sql = $"""
            SELECT {Sql.SubjectColumns}
            FROM subjects
            WHERE tenant_id = @tenantId AND external_id = @externalId
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<SubjectRecord>(
            new CommandDefinition(sql, new { tenantId, externalId }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task<SubjectMetadata?> GetMetadataAsync(Guid tenantId, string externalId, CancellationToken cancellationToken)
    {
        const string sql = $"""
            SELECT {Sql.SubjectMetadataColumns}
            FROM subjects
            WHERE tenant_id = @tenantId AND external_id = @externalId
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<SubjectMetadata>(
            new CommandDefinition(sql, new { tenantId, externalId }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task<bool> ExistsAsync(Guid tenantId, string externalId, CancellationToken cancellationToken)
    {
        const string sql = "SELECT EXISTS (SELECT 1 FROM subjects WHERE tenant_id = @tenantId AND external_id = @externalId)";
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(sql, new { tenantId, externalId }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task<SubjectUpsertResult?> UpsertAsync(SubjectRecord subject, bool replace, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO subjects (
                id, tenant_id, external_id, display_name, embedding_dim, engine_id,
                transform_version, template_version, ciphertext, nonce, tag, quality,
                images_count, consent_at, consent_version, created_at, updated_at)
            VALUES (
                @Id, @TenantId, @ExternalId, @DisplayName, @EmbeddingDim, @EngineId,
                @TransformVersion, 1, @Ciphertext, @Nonce, @Tag, @Quality,
                @ImagesCount, @ConsentAt, @ConsentVersion, @CreatedAt, @UpdatedAt)
            ON CONFLICT (tenant_id, external_id) DO UPDATE SET
                display_name      = EXCLUDED.display_name,
                embedding_dim     = EXCLUDED.embedding_dim,
                engine_id         = EXCLUDED.engine_id,
                transform_version = EXCLUDED.transform_version,
                ciphertext        = EXCLUDED.ciphertext,
                nonce             = EXCLUDED.nonce,
                tag               = EXCLUDED.tag,
                quality           = EXCLUDED.quality,
                images_count      = EXCLUDED.images_count,
                consent_at        = EXCLUDED.consent_at,
                consent_version   = EXCLUDED.consent_version,
                updated_at        = EXCLUDED.updated_at,
                template_version  = subjects.template_version + 1
            WHERE @replace
            RETURNING id AS subject_id, template_version, created_at
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<SubjectUpsertResult>(
            new CommandDefinition(
                sql,
                new
                {
                    subject.Id,
                    subject.TenantId,
                    subject.ExternalId,
                    subject.DisplayName,
                    subject.EmbeddingDim,
                    subject.EngineId,
                    subject.TransformVersion,
                    subject.Ciphertext,
                    subject.Nonce,
                    subject.Tag,
                    subject.Quality,
                    subject.ImagesCount,
                    subject.ConsentAt,
                    subject.ConsentVersion,
                    subject.CreatedAt,
                    subject.UpdatedAt,
                    replace
                },
                commandTimeout: _timeout,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(Guid tenantId, string externalId, CancellationToken cancellationToken)
    {
        const string sql = "DELETE FROM subjects WHERE tenant_id = @tenantId AND external_id = @externalId";
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.ExecuteAsync(
            new CommandDefinition(sql, new { tenantId, externalId }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        return rows > 0;
    }
}

public sealed class PostgresTenantRepository : ITenantRepository
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly int _timeout;

    public PostgresTenantRepository(NpgsqlDataSource dataSource, int commandTimeoutSeconds)
    {
        _dataSource = dataSource;
        _timeout = commandTimeoutSeconds;
    }

    public async Task<TenantRecord?> GetAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        const string sql = "SELECT * FROM tenants WHERE id = @tenantId";
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<TenantRecord>(
            new CommandDefinition(sql, new { tenantId }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken)
    {
        const string sql = "SELECT * FROM tenants ORDER BY created_at";
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<TenantRecord>(
            new CommandDefinition(sql, commandTimeout: _timeout, cancellationToken: cancellationToken)).ConfigureAwait(false);
        return rows.AsList();
    }

    public async Task CreateWithApiKeyAsync(TenantRecord tenant, ApiKeyRecord bootstrapKey, CancellationToken cancellationToken)
    {
        const string tenantSql = """
            INSERT INTO tenants (
                id, name, status, wrapped_dek, dek_nonce, dek_tag,
                wrapped_transform_key, transform_nonce, transform_tag,
                transform_version, kek_version, created_at, updated_at)
            VALUES (
                @Id, @Name, @Status, @WrappedDek, @DekNonce, @DekTag,
                @WrappedTransformKey, @TransformNonce, @TransformTag,
                @TransformVersion, @KekVersion, @CreatedAt, @UpdatedAt)
            """;

        const string keySql = """
            INSERT INTO api_keys (id, tenant_id, name, key_prefix, key_hash, scopes, created_at, expires_at)
            VALUES (@Id, @TenantId, @Name, @KeyPrefix, @KeyHash, @Scopes, @CreatedAt, @ExpiresAt)
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(new CommandDefinition(tenantSql, tenant, transaction, _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        await connection.ExecuteAsync(new CommandDefinition(keySql, bootstrapKey, transaction, _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateTransformKeyAsync(TenantRecord tenant, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE tenants SET
                wrapped_transform_key = @WrappedTransformKey,
                transform_nonce = @TransformNonce,
                transform_tag = @TransformTag,
                transform_version = @TransformVersion,
                kek_version = @KekVersion,
                updated_at = @UpdatedAt
            WHERE id = @Id
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(sql, tenant, commandTimeout: _timeout, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task UpdateWrappedKeysAsync(TenantRecord tenant, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE tenants SET
                wrapped_dek = @WrappedDek,
                dek_nonce = @DekNonce,
                dek_tag = @DekTag,
                wrapped_transform_key = @WrappedTransformKey,
                transform_nonce = @TransformNonce,
                transform_tag = @TransformTag,
                kek_version = @KekVersion,
                updated_at = @UpdatedAt
            WHERE id = @Id
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(sql, tenant, commandTimeout: _timeout, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }
}

public sealed class PostgresApiKeyRepository : IApiKeyRepository
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly int _timeout;

    public PostgresApiKeyRepository(NpgsqlDataSource dataSource, int commandTimeoutSeconds)
    {
        _dataSource = dataSource;
        _timeout = commandTimeoutSeconds;
    }

    public async Task<ApiKeyLookup?> FindByPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT k.id, k.tenant_id, k.key_hash, k.scopes, k.expires_at, k.revoked_at,
                   t.status AS tenant_status
            FROM api_keys k
            JOIN tenants t ON t.id = k.tenant_id
            WHERE k.key_prefix = @prefix
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<ApiKeyLookup>(
            new CommandDefinition(sql, new { prefix }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task<ApiKeyRecord?> GetAsync(Guid keyId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, tenant_id, name, key_prefix, key_hash, scopes, created_at,
                   expires_at, revoked_at, last_used_at
            FROM api_keys WHERE id = @keyId
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<ApiKeyRecord>(
            new CommandDefinition(sql, new { keyId }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task CreateAsync(ApiKeyRecord record, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO api_keys (id, tenant_id, name, key_prefix, key_hash, scopes, created_at, expires_at)
            VALUES (@Id, @TenantId, @Name, @KeyPrefix, @KeyHash, @Scopes, @CreatedAt, @ExpiresAt)
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(sql, record, commandTimeout: _timeout, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<bool> RevokeAsync(Guid keyId, DateTimeOffset revokedAt, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE api_keys SET revoked_at = @revokedAt
            WHERE id = @keyId AND revoked_at IS NULL
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.ExecuteAsync(
            new CommandDefinition(sql, new { keyId, revokedAt }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        return rows > 0;
    }

    public async Task TouchAsync(Guid keyId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        const string sql = "UPDATE api_keys SET last_used_at = @at WHERE id = @keyId";
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(sql, new { keyId, at }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ApiKeyRecord>> ListByTenantAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, tenant_id, name, key_prefix, key_hash, scopes, created_at,
                   expires_at, revoked_at, last_used_at
            FROM api_keys WHERE tenant_id = @tenantId ORDER BY created_at DESC
            """;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<ApiKeyRecord>(
            new CommandDefinition(sql, new { tenantId }, commandTimeout: _timeout, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        return rows.AsList();
    }
}
