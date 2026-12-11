using System.Globalization;
using System.Security.Cryptography;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;
using FaceVerify.Core.Security;

namespace FaceVerify.Core.Services;

public sealed class AdminService
{
    private readonly ITenantRepository _tenants;
    private readonly IApiKeyRepository _apiKeys;
    private readonly IKeyProtector _protector;
    private readonly ApiKeyTool _apiKeyTool;
    private readonly IAuditSink _audit;
    private readonly TimeProvider _clock;

    public AdminService(
        ITenantRepository tenants,
        IApiKeyRepository apiKeys,
        IKeyProtector protector,
        ApiKeyTool apiKeyTool,
        IAuditSink audit,
        TimeProvider clock)
    {
        _tenants = tenants;
        _apiKeys = apiKeys;
        _protector = protector;
        _apiKeyTool = apiKeyTool;
        _audit = audit;
        _clock = clock;
    }

    public async Task<CreateTenantResult> CreateTenantAsync(
        CreateTenantRequest request,
        string? requestId,
        string? clientIp,
        CancellationToken cancellationToken)
    {
        if (!InputRules.IsValidTenantName(request.Name))
        {
            throw FaceVerifyException.Invalid(ErrorCodes.InvalidRequest, "Tenant name is required (max 128 characters).");
        }

        var now = _clock.GetUtcNow();
        var tenantId = Guid.CreateVersion7();
        var dek = RandomNumberGenerator.GetBytes(CryptoConstants.KeySizeBytes);
        var transformKey = RandomNumberGenerator.GetBytes(CryptoConstants.KeySizeBytes);
        var generatedKey = _apiKeyTool.Generate();

        try
        {
            var wrappedDek = _protector.Wrap(dek);
            var wrappedTransform = _protector.Wrap(transformKey);

            var tenant = new TenantRecord
            {
                Id = tenantId,
                Name = request.Name.Trim(),
                Status = TenantStatus.Active,
                WrappedDek = wrappedDek.Ciphertext,
                DekNonce = wrappedDek.Nonce,
                DekTag = wrappedDek.Tag,
                WrappedTransformKey = wrappedTransform.Ciphertext,
                TransformNonce = wrappedTransform.Nonce,
                TransformTag = wrappedTransform.Tag,
                TransformVersion = 1,
                KekVersion = _protector.CurrentKekVersion,
                CreatedAt = now,
                UpdatedAt = now
            };

            var key = new ApiKeyRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Name = "bootstrap",
                KeyPrefix = generatedKey.Prefix,
                KeyHash = generatedKey.Hash,
                Scopes = Scopes.All,
                CreatedAt = now
            };

            await _tenants.CreateWithApiKeyAsync(tenant, key, cancellationToken).ConfigureAwait(false);

            await _audit.WriteAsync(new AuditEvent(
                tenantId,
                AuditEventTypes.TenantCreated,
                AuditOutcomes.Success,
                null,
                null,
                requestId,
                clientIp,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["key_prefix"] = key.KeyPrefix
                },
                now), cancellationToken).ConfigureAwait(false);

            return new CreateTenantResult(tenantId, generatedKey.Key, generatedKey.Prefix, key.Scopes, now);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(transformKey);
        }
    }

    public async Task<CreatedApiKeyResult> CreateApiKeyAsync(
        Guid tenantId,
        CreateApiKeyRequest request,
        string? requestId,
        string? clientIp,
        CancellationToken cancellationToken)
    {
        if (!InputRules.IsValidKeyName(request.Name))
        {
            throw FaceVerifyException.Invalid(ErrorCodes.InvalidRequest, "Key name is required (max 128 characters).");
        }

        var requestedScopes = request.Scopes ?? [];
        if (requestedScopes.Length == 0 || requestedScopes.Any(static scope => !Scopes.IsValid(scope)))
        {
            throw FaceVerifyException.Invalid(
                ErrorCodes.InvalidRequest,
                $"scopes must contain one or more of: {string.Join(", ", Scopes.All)}.");
        }

        var now = _clock.GetUtcNow();
        if (request.ExpiresAt is { } expiry && expiry <= now)
        {
            throw FaceVerifyException.Invalid(ErrorCodes.InvalidRequest, "expiresAt must be in the future.");
        }

        var tenant = await _tenants.GetAsync(tenantId, cancellationToken).ConfigureAwait(false)
            ?? throw FaceVerifyException.NotFound();
        if (!string.Equals(tenant.Status, TenantStatus.Active, StringComparison.Ordinal))
        {
            throw FaceVerifyException.Forbidden("Tenant is not active.");
        }

        var generatedKey = _apiKeyTool.Generate();
        var key = new ApiKeyRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = request.Name.Trim(),
            KeyPrefix = generatedKey.Prefix,
            KeyHash = generatedKey.Hash,
            Scopes = Scopes.Normalize(requestedScopes),
            CreatedAt = now,
            ExpiresAt = request.ExpiresAt
        };

        await _apiKeys.CreateAsync(key, cancellationToken).ConfigureAwait(false);

        await _audit.WriteAsync(new AuditEvent(
            tenantId,
            AuditEventTypes.ApiKeyCreated,
            AuditOutcomes.Success,
            null,
            null,
            requestId,
            clientIp,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["key_prefix"] = key.KeyPrefix,
                ["scopes"] = string.Join(',', key.Scopes)
            },
            now), cancellationToken).ConfigureAwait(false);

        return new CreatedApiKeyResult(
            key.Id,
            tenantId,
            generatedKey.Key,
            generatedKey.Prefix,
            key.Scopes,
            key.ExpiresAt);
    }

    public async Task RevokeApiKeyAsync(
        Guid keyId,
        string? requestId,
        string? clientIp,
        CancellationToken cancellationToken)
    {
        var key = await _apiKeys.GetAsync(keyId, cancellationToken).ConfigureAwait(false)
            ?? throw FaceVerifyException.NotFound();

        var now = _clock.GetUtcNow();
        var revoked = await _apiKeys.RevokeAsync(keyId, now, cancellationToken).ConfigureAwait(false);
        if (!revoked)
        {
            throw FaceVerifyException.NotFound();
        }

        await _audit.WriteAsync(new AuditEvent(
            key.TenantId,
            AuditEventTypes.ApiKeyRevoked,
            AuditOutcomes.Success,
            null,
            null,
            requestId,
            clientIp,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["key_prefix"] = key.KeyPrefix
            },
            now), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ApiKeyInfo>> ListApiKeysAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        _ = await _tenants.GetAsync(tenantId, cancellationToken).ConfigureAwait(false)
            ?? throw FaceVerifyException.NotFound();

        var keys = await _apiKeys.ListByTenantAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return keys.Select(static k => new ApiKeyInfo(
            k.Id,
            k.Name,
            k.KeyPrefix,
            k.Scopes,
            k.CreatedAt,
            k.ExpiresAt,
            k.RevokedAt,
            k.LastUsedAt)).ToArray();
    }

    /// <summary>
    /// Generates a new tenant transform key. All existing templates become unusable and
    /// subjects must re-enroll. This is the biometric "revocation" mechanism.
    /// </summary>
    public async Task<RotateTransformResult> RotateTransformAsync(
        Guid tenantId,
        string? requestId,
        string? clientIp,
        CancellationToken cancellationToken)
    {
        var tenant = await _tenants.GetAsync(tenantId, cancellationToken).ConfigureAwait(false)
            ?? throw FaceVerifyException.NotFound();

        var newTransformKey = RandomNumberGenerator.GetBytes(CryptoConstants.KeySizeBytes);
        try
        {
            var wrapped = _protector.Wrap(newTransformKey);
            tenant.WrappedTransformKey = wrapped.Ciphertext;
            tenant.TransformNonce = wrapped.Nonce;
            tenant.TransformTag = wrapped.Tag;
            tenant.TransformVersion += 1;
            tenant.KekVersion = _protector.CurrentKekVersion;
            tenant.UpdatedAt = _clock.GetUtcNow();

            await _tenants.UpdateTransformKeyAsync(tenant, cancellationToken).ConfigureAwait(false);

            await _audit.WriteAsync(new AuditEvent(
                tenantId,
                AuditEventTypes.TransformRotated,
                AuditOutcomes.Success,
                null,
                null,
                requestId,
                clientIp,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["transform_version"] = tenant.TransformVersion.ToString(CultureInfo.InvariantCulture)
                },
                tenant.UpdatedAt), cancellationToken).ConfigureAwait(false);

            return new RotateTransformResult(tenantId, tenant.TransformVersion);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(newTransformKey);
        }
    }

    /// <summary>Re-wraps all tenant keys with the current KEK after a KEK rotation.</summary>
    public async Task<RewrapResult> RewrapTenantKeysAsync(
        string? requestId,
        string? clientIp,
        CancellationToken cancellationToken)
    {
        var tenants = await _tenants.ListAsync(cancellationToken).ConfigureAwait(false);
        var rewrapped = 0;
        var failures = 0;

        foreach (var tenant in tenants)
        {
            byte[]? dek = null;
            byte[]? transformKey = null;
            try
            {
                var wrappedDek = new WrappedKey(tenant.WrappedDek, tenant.DekNonce, tenant.DekTag, tenant.KekVersion);
                var wrappedTransform = new WrappedKey(
                    tenant.WrappedTransformKey,
                    tenant.TransformNonce,
                    tenant.TransformTag,
                    tenant.KekVersion);

                dek = _protector.Unwrap(wrappedDek);
                transformKey = _protector.Unwrap(wrappedTransform);

                var newDek = _protector.Wrap(dek);
                var newTransform = _protector.Wrap(transformKey);

                tenant.WrappedDek = newDek.Ciphertext;
                tenant.DekNonce = newDek.Nonce;
                tenant.DekTag = newDek.Tag;
                tenant.WrappedTransformKey = newTransform.Ciphertext;
                tenant.TransformNonce = newTransform.Nonce;
                tenant.TransformTag = newTransform.Tag;
                tenant.KekVersion = _protector.CurrentKekVersion;
                tenant.UpdatedAt = _clock.GetUtcNow();

                await _tenants.UpdateWrappedKeysAsync(tenant, cancellationToken).ConfigureAwait(false);
                rewrapped++;

                await _audit.WriteAsync(new AuditEvent(
                    tenant.Id,
                    AuditEventTypes.KekRewrapped,
                    AuditOutcomes.Success,
                    null,
                    null,
                    requestId,
                    clientIp,
                    null,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["kek_version"] = _protector.CurrentKekVersion.ToString(CultureInfo.InvariantCulture)
                    },
                    tenant.UpdatedAt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                failures++;
                await _audit.WriteAsync(new AuditEvent(
                    tenant.Id,
                    AuditEventTypes.KekRewrapped,
                    AuditOutcomes.Failure,
                    null,
                    null,
                    requestId,
                    clientIp,
                    null,
                    null,
                    _clock.GetUtcNow()), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (dek is not null)
                {
                    CryptographicOperations.ZeroMemory(dek);
                }

                if (transformKey is not null)
                {
                    CryptographicOperations.ZeroMemory(transformKey);
                }
            }
        }

        return new RewrapResult(rewrapped, failures);
    }
}
