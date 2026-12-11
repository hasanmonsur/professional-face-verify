namespace FaceVerify.Api.Contracts;

public sealed record ErrorBody(string Code, string Message, string RequestId);
public sealed record ErrorResponse(ErrorBody Error);

public sealed record EnrollResponse(
    Guid SubjectId,
    string ExternalId,
    string? DisplayName,
    int ImagesAccepted,
    float Quality,
    int TemplateVersion,
    string Engine,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool Replaced);

public sealed record VerifyResponse(
    string RequestId,
    bool Verified,
    string Reason,
    float Similarity,
    float Distance,
    float Threshold,
    double Confidence,
    LivenessResponse Liveness,
    Guid SubjectId,
    int TemplateVersion,
    string Engine,
    double LatencyMs);

public sealed record LivenessResponse(bool Evaluated, bool Passed, float? Score, string? Reason, double LatencyMs);
public sealed record LivenessOnlyResponse(string RequestId, bool Passed, float? Score, string? Reason, double LatencyMs);

public sealed record SubjectResponse(
    Guid SubjectId,
    string ExternalId,
    string? DisplayName,
    string Engine,
    int TemplateVersion,
    int ImagesCount,
    float Quality,
    DateTimeOffset ConsentAt,
    string ConsentVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateTenantBody(string Name);
public sealed record CreateTenantResponse(Guid TenantId, string ApiKey, string KeyPrefix, string[] Scopes, DateTimeOffset CreatedAt);

public sealed record CreateApiKeyBody(string Name, string[] Scopes, DateTimeOffset? ExpiresAt);
public sealed record CreateApiKeyResponse(Guid KeyId, Guid TenantId, string ApiKey, string KeyPrefix, string[] Scopes, DateTimeOffset? ExpiresAt);

public sealed record ApiKeyResponse(
    Guid Id,
    string Name,
    string KeyPrefix,
    string[] Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt);

public sealed record RotateTransformResponse(Guid TenantId, int TransformVersion, bool ReenrollmentRequired);
public sealed record RewrapResponse(int TenantsRewrapped, int Failures);

public sealed record HealthResponse(
    string Status,
    string Service,
    string Detail,
    string Engine,
    DateTimeOffset CheckedAt);

/// <summary>Detailed breakdown of why a verification decision was made.</summary>
public sealed record VerifyDiagnoseResponse(
    string RequestId,
    string ExternalId,
    bool SubjectFound,
    string? SubjectEngineId,
    int? SubjectEmbeddingDim,
    int? SubjectTransformVersion,
    int? CurrentTransformVersion,
    bool EngineCompatible,
    bool TemplateReadable,
    FaceAnalysis ProbeAnalysis,
    DistanceBreakdown? Distance,
    DecisionFactors Decision,
    string[] Suggestions);

/// <summary>Engine-level analysis of the probe image.</summary>
public sealed record FaceAnalysis(
    int FaceCount,
    float DetectionScore,
    float FaceAreaRatio,
    bool EmbeddingPresent,
    int? EmbeddingDim,
    bool LivenessEvaluated,
    bool? LivenessPassed,
    float? LivenessScore,
    string? LivenessReason,
    double LatencyMs);

/// <summary>Distance computation between probe and enrolled template.</summary>
public sealed record DistanceBreakdown(
    float Similarity,
    float Distance,
    float Threshold,
    bool WithinThreshold,
    double Confidence,
    bool TemplateDecrypted);

/// <summary>Factors that contributed to the final decision.</summary>
public sealed record DecisionFactors(
    bool Verified,
    string Reason,
    string[] Blockers,
    bool RequireLiveness,
    bool LivenessSatisfied);
