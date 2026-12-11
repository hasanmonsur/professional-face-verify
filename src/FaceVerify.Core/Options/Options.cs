namespace FaceVerify.Core.Options;

public sealed class FaceVerificationOptions
{
    public const string SectionName = "Face";

    /// <summary>Cosine distance threshold (1 - similarity). buffalo_l default is 0.35.</summary>
    public float MatchThreshold { get; set; } = 0.35f;
    public float MinThreshold { get; set; } = 0.05f;
    public float MaxThreshold { get; set; } = 0.90f;
    public bool RequireLivenessOnVerify { get; set; }
    public EnrollmentOptions Enrollment { get; set; } = new();
}

public sealed class EnrollmentOptions
{
    public int MinImages { get; set; } = 1;
    public int MaxImages { get; set; } = 5;
    public bool RequireLiveness { get; set; } = true;
    public float MinDetectionScore { get; set; } = 0.60f;
    public float MinFaceAreaRatio { get; set; } = 0.02f;
    public float MinPairwiseSimilarity { get; set; } = 0.50f;
}

public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    /// <summary>
    /// Versioned key-encryption keys (base64, 32 bytes). Current version wraps new keys.
    /// Previous versions must remain available until <c>POST /v1/admin/kek/rewrap</c> completes.
    /// </summary>
    public Dictionary<int, string> Keys { get; set; } = [];
    public int CurrentKekVersion { get; set; } = 1;

    /// <summary>Server-side pepper mixed into API-key HMACs. Base64, at least 32 bytes.</summary>
    public string ApiKeyPepperBase64 { get; set; } = string.Empty;

    /// <summary>HMAC key used for audit integrity and identifier hashing. Base64, 32 bytes.</summary>
    public string AuditHmacBase64 { get; set; } = string.Empty;

    /// <summary>SHA-256 of the admin key, hex or base64. Preferred in Production.</summary>
    public string AdminKeySha256 { get; set; } = string.Empty;

    /// <summary>Plain admin key. Development only; rejected in Production.</summary>
    public string AdminKey { get; set; } = string.Empty;

    /// <summary>Lifetime of the negative/positive API key resolution cache. Zero disables caching.</summary>
    public int ApiKeyCacheSeconds { get; set; }
}

public sealed class EngineOptions
{
    public const string SectionName = "Engine";

    /// <summary>Mock (Development only) or Native.</summary>
    public string Mode { get; set; } = "Native";
    public string ModelId { get; set; } = "buffalo_l";
    public int EmbeddingDimension { get; set; } = 512;
    public bool SupportsLiveness { get; set; } = true;

    /// <summary>
    /// Operator attestation that commercial rights for the model weights have been obtained.
    /// Required in Production for non-commercial packs; it does not itself grant a license.
    /// </summary>
    public bool CommercialUseAcknowledged { get; set; }

    public NativeEngineOptions Native { get; set; } = new();

    public static bool IsCommercialFriendly(string modelId) =>
        modelId.StartsWith("yunet", StringComparison.OrdinalIgnoreCase);
}

public sealed class NativeEngineOptions
{
    /// <summary>Path to libfacedetect.so / facedetect.dll / libfacedetect.dylib.</summary>
    public string LibraryPath { get; set; } = string.Empty;
    public string ModelPath { get; set; } = string.Empty;

    /// <summary>Dedicated inference workers. Each worker loads its own GGUF context.</summary>
    public int Workers { get; set; } = 4;
    public int QueueCapacityPerWorker { get; set; } = 64;
    public int QueueTimeoutMs { get; set; } = 250;

    /// <summary>Directory for short-lived image staging files. Must be on an encrypted volume.</summary>
    public string TempDirectory { get; set; } = string.Empty;
}

public sealed class ImageOptions
{
    public const string SectionName = "Images";

    public int MinBytes { get; set; } = 1024;
    public int MaxBytes { get; set; } = 4 * 1024 * 1024;
    public int MaxWidth { get; set; } = 8192;
    public int MaxHeight { get; set; } = 8192;
    public long MaxPixels { get; set; } = 16_000_000;
}

public sealed class LimitsOptions
{
    public const string SectionName = "Limits";

    public int VerifyRequestsPerSecond { get; set; } = 200;
    public int VerifyBurst { get; set; } = 400;
    public int EnrollRequestsPerSecond { get; set; } = 20;
    public int EnrollBurst { get; set; } = 40;
    public int AdminRequestsPerSecond { get; set; } = 10;
    public int AdminBurst { get; set; } = 20;
    public int RequestTimeoutSeconds { get; set; } = 30;
    public bool DisableRateLimiting { get; set; }
}

public sealed class AuditOptions
{
    public const string SectionName = "Audit";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Fraction of verification events persisted. Lifecycle/admin events are always persisted.
    /// Lower this under sustained six-figure QPS; metrics still count every decision.
    /// </summary>
    public double VerificationSampleRate { get; set; } = 1.0;
    public int QueueCapacity { get; set; } = 100_000;
    public int BatchSize { get; set; } = 256;
    public int FlushIntervalMs { get; set; } = 250;
}

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>Postgres or InMemory (Development/Testing only).</summary>
    public string Mode { get; set; } = "Postgres";
    public bool AutoMigrate { get; set; } = true;
    public int CommandTimeoutSeconds { get; set; } = 5;
}

public sealed class PostgresOptions
{
    public const string SectionName = "ConnectionStrings";
    public string Postgres { get; set; } = string.Empty;
}
