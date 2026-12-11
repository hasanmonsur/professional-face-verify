using FaceVerify.Core.Models;

namespace FaceVerify.Core.Abstractions;

public interface ISubjectRepository
{
    Task<SubjectRecord?> GetAsync(Guid tenantId, string externalId, CancellationToken cancellationToken);
    Task<SubjectMetadata?> GetMetadataAsync(Guid tenantId, string externalId, CancellationToken cancellationToken);
    Task<bool> ExistsAsync(Guid tenantId, string externalId, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts or replaces a subject atomically. Returns the stored id and template version,
    /// or <c>null</c> when the subject already exists and <paramref name="replace"/> is false.
    /// </summary>
    Task<SubjectUpsertResult?> UpsertAsync(SubjectRecord subject, bool replace, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(Guid tenantId, string externalId, CancellationToken cancellationToken);
}

public interface ITenantRepository
{
    Task<TenantRecord?> GetAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken);
    Task CreateWithApiKeyAsync(TenantRecord tenant, ApiKeyRecord bootstrapKey, CancellationToken cancellationToken);
    Task UpdateTransformKeyAsync(TenantRecord tenant, CancellationToken cancellationToken);
    Task UpdateWrappedKeysAsync(TenantRecord tenant, CancellationToken cancellationToken);
}

public interface IApiKeyRepository
{
    Task<ApiKeyLookup?> FindByPrefixAsync(string prefix, CancellationToken cancellationToken);
    Task<ApiKeyRecord?> GetAsync(Guid keyId, CancellationToken cancellationToken);
    Task CreateAsync(ApiKeyRecord record, CancellationToken cancellationToken);
    Task<bool> RevokeAsync(Guid keyId, DateTimeOffset revokedAt, CancellationToken cancellationToken);
    Task TouchAsync(Guid keyId, DateTimeOffset at, CancellationToken cancellationToken);
    Task<IReadOnlyList<ApiKeyRecord>> ListByTenantAsync(Guid tenantId, CancellationToken cancellationToken);
}

public interface IAuditSink
{
    /// <summary>Non-blocking write. Returns false when the bounded queue is full.</summary>
    ValueTask<bool> WriteAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default);
}

public interface IFaceEngine
{
    EngineDescriptor Descriptor { get; }

    /// <summary>
    /// Analyze an image: detect faces, run the recognizer, and optionally the anti-spoof check.
    /// Implementations must be safe for concurrent calls and should apply their own backpressure.
    /// </summary>
    ValueTask<FaceObservation> AnalyzeAsync(
        ImagePayload image,
        ImageInfo imageInfo,
        bool runLiveness,
        CancellationToken cancellationToken);
}

public interface IImageValidator
{
    ImageValidationResult Validate(ReadOnlySpan<byte> bytes, string? declaredContentType);
}

public interface ITemplateTransformer
{
    /// <summary>Applies a keyed, cosine-preserving orthogonal transform and L2-normalizes the result.</summary>
    float[] Transform(float[] embedding, ReadOnlySpan<byte> transformKey, int version);
}

public interface ITemplateCipher
{
    EncryptedTemplate Encrypt(float[] vector, ReadOnlySpan<byte> key, ReadOnlySpan<byte> associatedData);
    float[] Decrypt(EncryptedTemplate encryptedTemplate, ReadOnlySpan<byte> key, ReadOnlySpan<byte> associatedData);
}

public interface IKeyProtector
{
    int CurrentKekVersion { get; }
    WrappedKey Wrap(ReadOnlySpan<byte> plaintext);
    byte[] Unwrap(WrappedKey wrapped);
}

public interface ITenantKeyProvider
{
    Task<TenantKeys> GetAsync(Guid tenantId, CancellationToken cancellationToken);
}

public interface IApiKeyAuthenticator
{
    /// <summary>Resolves a presented API key to a tenant context, or null when invalid/revoked.</summary>
    Task<TenantContext?> AuthenticateAsync(string? presentedKey, CancellationToken cancellationToken);
}

public interface IAdminKeyValidator
{
    bool IsValid(string? presentedKey);
}

public interface IReadinessProbe
{
    Task<(bool Ready, string Detail)> CheckAsync(CancellationToken cancellationToken);
}
