using System.Collections.Concurrent;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace FaceVerify.Infrastructure.Persistence;

/// <summary>
/// Development/test repositories. They mirror the PostgreSQL semantics (atomic upsert,
/// version increments, id stability) closely enough for API contract tests, but they are
/// process-local and non-durable.
/// </summary>
public sealed class InMemorySubjectRepository : ISubjectRepository
{
    private readonly ConcurrentDictionary<(Guid TenantId, string ExternalId), SubjectRecord> _subjects = new();
    private readonly object _gate = new();

    public Task<SubjectRecord?> GetAsync(Guid tenantId, string externalId, CancellationToken cancellationToken)
    {
        _subjects.TryGetValue((tenantId, externalId), out var subject);
        return Task.FromResult(subject is null ? null : Clone(subject));
    }

    public Task<SubjectMetadata?> GetMetadataAsync(Guid tenantId, string externalId, CancellationToken cancellationToken)
    {
        _subjects.TryGetValue((tenantId, externalId), out var subject);
        if (subject is null)
        {
            return Task.FromResult<SubjectMetadata?>(null);
        }

        return Task.FromResult<SubjectMetadata?>(new SubjectMetadata
        {
            Id = subject.Id,
            ExternalId = subject.ExternalId,
            DisplayName = subject.DisplayName,
            EngineId = subject.EngineId,
            TemplateVersion = subject.TemplateVersion,
            ImagesCount = subject.ImagesCount,
            Quality = subject.Quality,
            ConsentAt = subject.ConsentAt,
            ConsentVersion = subject.ConsentVersion,
            CreatedAt = subject.CreatedAt,
            UpdatedAt = subject.UpdatedAt
        });
    }

    public Task<bool> ExistsAsync(Guid tenantId, string externalId, CancellationToken cancellationToken)
        => Task.FromResult(_subjects.ContainsKey((tenantId, externalId)));

    public Task<SubjectUpsertResult?> UpsertAsync(SubjectRecord subject, bool replace, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var key = (subject.TenantId, subject.ExternalId);
            if (_subjects.TryGetValue(key, out var existing))
            {
                if (!replace)
                {
                    return Task.FromResult<SubjectUpsertResult?>(null);
                }

                var updated = Clone(subject);
                updated.Id = existing.Id;
                updated.TemplateVersion = existing.TemplateVersion + 1;
                updated.CreatedAt = existing.CreatedAt;
                _subjects[key] = updated;
                return Task.FromResult<SubjectUpsertResult?>(
                    new SubjectUpsertResult(updated.Id, updated.TemplateVersion, updated.CreatedAt));
            }

            _subjects[key] = Clone(subject);
            return Task.FromResult<SubjectUpsertResult?>(new SubjectUpsertResult(subject.Id, 1, subject.CreatedAt));
        }
    }

    public Task<bool> DeleteAsync(Guid tenantId, string externalId, CancellationToken cancellationToken)
        => Task.FromResult(_subjects.TryRemove((tenantId, externalId), out _));

    private static SubjectRecord Clone(SubjectRecord s) => new()
    {
        Id = s.Id,
        TenantId = s.TenantId,
        ExternalId = s.ExternalId,
        DisplayName = s.DisplayName,
        EmbeddingDim = s.EmbeddingDim,
        EngineId = s.EngineId,
        TransformVersion = s.TransformVersion,
        TemplateVersion = s.TemplateVersion,
        Ciphertext = s.Ciphertext.ToArray(),
        Nonce = s.Nonce.ToArray(),
        Tag = s.Tag.ToArray(),
        Quality = s.Quality,
        ImagesCount = s.ImagesCount,
        ConsentAt = s.ConsentAt,
        ConsentVersion = s.ConsentVersion,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt
    };
}

public sealed class InMemoryTenantRepository : ITenantRepository
{
    private readonly ConcurrentDictionary<Guid, TenantRecord> _tenants = new();
    private readonly IServiceProvider _services;

    public InMemoryTenantRepository(IServiceProvider services) => _services = services;

    public Task<TenantRecord?> GetAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        _tenants.TryGetValue(tenantId, out var tenant);
        return Task.FromResult(tenant is null ? null : Clone(tenant));
    }

    public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<TenantRecord>>(_tenants.Values.Select(Clone).ToArray());

    public async Task CreateWithApiKeyAsync(TenantRecord tenant, ApiKeyRecord bootstrapKey, CancellationToken cancellationToken)
    {
        // Resolve lazily: the API-key repository itself depends on this repository.
        var apiKeys = _services.GetRequiredService<InMemoryApiKeyRepository>();
        await apiKeys.CreateAsync(bootstrapKey, cancellationToken).ConfigureAwait(false);
        _tenants[tenant.Id] = Clone(tenant);
    }

    public Task UpdateTransformKeyAsync(TenantRecord tenant, CancellationToken cancellationToken)
    {
        _tenants[tenant.Id] = Clone(tenant);
        return Task.CompletedTask;
    }

    public Task UpdateWrappedKeysAsync(TenantRecord tenant, CancellationToken cancellationToken)
    {
        _tenants[tenant.Id] = Clone(tenant);
        return Task.CompletedTask;
    }

    private static TenantRecord Clone(TenantRecord t) => new()
    {
        Id = t.Id,
        Name = t.Name,
        Status = t.Status,
        WrappedDek = t.WrappedDek.ToArray(),
        DekNonce = t.DekNonce.ToArray(),
        DekTag = t.DekTag.ToArray(),
        WrappedTransformKey = t.WrappedTransformKey.ToArray(),
        TransformNonce = t.TransformNonce.ToArray(),
        TransformTag = t.TransformTag.ToArray(),
        TransformVersion = t.TransformVersion,
        KekVersion = t.KekVersion,
        CreatedAt = t.CreatedAt,
        UpdatedAt = t.UpdatedAt
    };
}

public sealed class InMemoryApiKeyRepository : IApiKeyRepository
{
    private readonly ConcurrentDictionary<Guid, ApiKeyRecord> _keys = new();
    private readonly ITenantRepository _tenants;

    public InMemoryApiKeyRepository(ITenantRepository tenants) => _tenants = tenants;

    public async Task<ApiKeyLookup?> FindByPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        var key = _keys.Values.FirstOrDefault(k => string.Equals(k.KeyPrefix, prefix, StringComparison.Ordinal));
        if (key is null)
        {
            return null;
        }

        var tenant = await _tenants.GetAsync(key.TenantId, cancellationToken).ConfigureAwait(false);
        return new ApiKeyLookup
        {
            Id = key.Id,
            TenantId = key.TenantId,
            KeyHash = key.KeyHash.ToArray(),
            Scopes = key.Scopes.ToArray(),
            ExpiresAt = key.ExpiresAt,
            RevokedAt = key.RevokedAt,
            TenantStatus = tenant?.Status ?? "missing"
        };
    }

    public Task<ApiKeyRecord?> GetAsync(Guid keyId, CancellationToken cancellationToken)
    {
        _keys.TryGetValue(keyId, out var key);
        return Task.FromResult(key is null ? null : Clone(key));
    }

    public Task CreateAsync(ApiKeyRecord record, CancellationToken cancellationToken)
    {
        _keys[record.Id] = Clone(record);
        return Task.CompletedTask;
    }

    public Task<bool> RevokeAsync(Guid keyId, DateTimeOffset revokedAt, CancellationToken cancellationToken)
    {
        if (!_keys.TryGetValue(keyId, out var key) || key.RevokedAt is not null)
        {
            return Task.FromResult(false);
        }

        var updated = Clone(key);
        updated.RevokedAt = revokedAt;
        _keys[keyId] = updated;
        return Task.FromResult(true);
    }

    public Task TouchAsync(Guid keyId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (_keys.TryGetValue(keyId, out var key))
        {
            var updated = Clone(key);
            updated.LastUsedAt = at;
            _keys[keyId] = updated;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ApiKeyRecord>> ListByTenantAsync(Guid tenantId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ApiKeyRecord>>(
            _keys.Values.Where(k => k.TenantId == tenantId)
                .OrderByDescending(k => k.CreatedAt)
                .Select(Clone)
                .ToArray());

    private static ApiKeyRecord Clone(ApiKeyRecord k) => new()
    {
        Id = k.Id,
        TenantId = k.TenantId,
        Name = k.Name,
        KeyPrefix = k.KeyPrefix,
        KeyHash = k.KeyHash.ToArray(),
        Scopes = k.Scopes.ToArray(),
        CreatedAt = k.CreatedAt,
        ExpiresAt = k.ExpiresAt,
        RevokedAt = k.RevokedAt,
        LastUsedAt = k.LastUsedAt
    };
}
