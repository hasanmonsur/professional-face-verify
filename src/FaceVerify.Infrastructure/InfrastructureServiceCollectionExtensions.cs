using Dapper;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Options;
using FaceVerify.Core.Security;
using FaceVerify.Core.Services;
using FaceVerify.Infrastructure.Audit;
using FaceVerify.Infrastructure.Engine;
using FaceVerify.Infrastructure.Images;
using FaceVerify.Infrastructure.Persistence;
using FaceVerify.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FaceVerify.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddFaceVerifyInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;

        var storage = configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
        var security = configuration.GetSection(SecurityOptions.SectionName).Get<SecurityOptions>() ?? new SecurityOptions();
        var face = configuration.GetSection(FaceVerificationOptions.SectionName).Get<FaceVerificationOptions>() ?? new FaceVerificationOptions();
        var engine = configuration.GetSection(EngineOptions.SectionName).Get<EngineOptions>() ?? new EngineOptions();
        var images = configuration.GetSection(ImageOptions.SectionName).Get<ImageOptions>() ?? new ImageOptions();
        var limits = configuration.GetSection(LimitsOptions.SectionName).Get<LimitsOptions>() ?? new LimitsOptions();
        var audit = configuration.GetSection(AuditOptions.SectionName).Get<AuditOptions>() ?? new AuditOptions();

        ValidateCommon(storage, security, engine, face, images, limits, audit, environment);

        services.AddSingleton(storage);
        services.AddSingleton(security);
        services.AddSingleton(face);
        services.AddSingleton(engine);
        services.AddSingleton(images);
        services.AddSingleton(limits);
        services.AddSingleton(audit);
        services.AddSingleton(TimeProvider.System);

        services.AddSingleton(_ => ApiKeyTool.FromOptions(security));
        services.AddSingleton<IKeyProtector, KekKeyProtector>();
        services.AddSingleton<ITenantKeyProvider, TenantKeyProvider>();
        services.AddSingleton<ITemplateTransformer, SignedPermutationTransformer>();
        services.AddSingleton<ITemplateCipher, AesGcmTemplateCipher>();
        services.AddSingleton<IImageValidator, MagicByteImageValidator>();
        services.AddSingleton<IApiKeyAuthenticator, ApiKeyAuthenticator>();
        services.AddSingleton<IAdminKeyValidator, AdminKeyValidator>();

        RegisterStorage(services, configuration, environment, storage, security, audit);
        RegisterEngine(services, engine);

        services.AddSingleton<EnrollmentService>();
        services.AddSingleton<VerificationService>();
        services.AddSingleton<LivenessService>();
        services.AddSingleton<SubjectService>();
        services.AddSingleton<AdminService>();

        return services;
    }

    private static void RegisterStorage(
        IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        StorageOptions storage,
        SecurityOptions security,
        AuditOptions audit)
    {
        if (string.Equals(storage.Mode, "InMemory", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<InMemoryTenantRepository>();
            services.AddSingleton<ITenantRepository>(sp => sp.GetRequiredService<InMemoryTenantRepository>());
            services.AddSingleton<InMemorySubjectRepository>();
            services.AddSingleton<ISubjectRepository>(sp => sp.GetRequiredService<InMemorySubjectRepository>());
            services.AddSingleton<InMemoryApiKeyRepository>();
            services.AddSingleton<IApiKeyRepository>(sp => sp.GetRequiredService<InMemoryApiKeyRepository>());
            if (audit.Enabled)
            {
                services.AddSingleton<InMemoryAuditSink>();
                services.AddSingleton<IAuditSink>(sp => sp.GetRequiredService<InMemoryAuditSink>());
            }
            else
            {
                services.AddSingleton<IAuditSink, NullAuditSink>();
            }

            services.AddSingleton<IReadinessProbe, InMemoryReadinessProbe>();
            return;
        }

        if (!string.Equals(storage.Mode, "Postgres", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Storage:Mode '{storage.Mode}' is not supported.");
        }

        var connectionString = configuration.GetConnectionString("Postgres")
            ?? configuration["ConnectionStrings:Postgres"]
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");

        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.ConnectionStringBuilder.ApplicationName ??= "faceverify";
        var dataSource = builder.Build();
        services.AddSingleton(dataSource);

        services.AddSingleton<ISubjectRepository>(sp =>
            new PostgresSubjectRepository(sp.GetRequiredService<NpgsqlDataSource>(), storage.CommandTimeoutSeconds));
        services.AddSingleton<ITenantRepository>(sp =>
            new PostgresTenantRepository(sp.GetRequiredService<NpgsqlDataSource>(), storage.CommandTimeoutSeconds));
        services.AddSingleton<IApiKeyRepository>(sp =>
            new PostgresApiKeyRepository(sp.GetRequiredService<NpgsqlDataSource>(), storage.CommandTimeoutSeconds));

        services.AddSingleton<PostgresDatabaseInitializer>();
        services.AddSingleton<IReadinessProbe, PostgresReadinessProbe>();

        if (!audit.Enabled)
        {
            services.AddSingleton<IAuditSink, NullAuditSink>();
            return;
        }

        var auditKey = Convert.FromBase64String(security.AuditHmacBase64);
        services.AddSingleton(sp => new PostgresAuditPipeline(
            sp.GetRequiredService<NpgsqlDataSource>(),
            audit,
            auditKey.ToArray(),
            sp.GetRequiredService<ILogger<PostgresAuditPipeline>>()));
        services.AddSingleton<IAuditSink>(sp => sp.GetRequiredService<PostgresAuditPipeline>());
        services.AddHostedService(sp => sp.GetRequiredService<PostgresAuditPipeline>());
    }

    private static void RegisterEngine(IServiceCollection services, EngineOptions engine)
    {
        if (string.Equals(engine.Mode, "Mock", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IFaceEngine, MockFaceEngine>();
            return;
        }

        if (!string.Equals(engine.Mode, "Native", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Engine:Mode '{engine.Mode}' is not supported.");
        }

        if (engine.EmbeddingDimension <= 0)
        {
            throw new InvalidOperationException("Engine:EmbeddingDimension must be positive.");
        }

        if (engine.SupportsLiveness &&
            !engine.ModelId.StartsWith("buffalo_l", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Engine:SupportsLiveness=true is only valid for the buffalo_l pack, which bundles the MiniFASNet ensemble. " +
                "Use SupportsLiveness=false for other packs or add a dedicated liveness engine.");
        }

        if (!EngineOptions.IsCommercialFriendly(engine.ModelId) && !engine.CommercialUseAcknowledged)
        {
            throw new InvalidOperationException(
                $"Model pack '{engine.ModelId}' is non-commercial. Set Engine:CommercialUseAcknowledged=true only if you have " +
                "commercial rights, or deploy the Apache-2.0 yunet-sface pack.");
        }

        services.AddSingleton<IFaceEngine, NativeFaceEngine>();
    }

    private static void ValidateTuning(
        StorageOptions storage,
        SecurityOptions security,
        EngineOptions engine,
        FaceVerificationOptions face,
        ImageOptions images,
        LimitsOptions limits,
        AuditOptions audit)
    {
        if (string.IsNullOrWhiteSpace(engine.ModelId))
        {
            throw new InvalidOperationException("Engine:ModelId is required.");
        }

        if (engine.Native.Workers < 1 || engine.Native.QueueCapacityPerWorker < 1)
        {
            throw new InvalidOperationException(
                "Engine:Native:Workers and Engine:Native:QueueCapacityPerWorker must be at least 1.");
        }

        if (engine.Native.QueueTimeoutMs < 0)
        {
            throw new InvalidOperationException("Engine:Native:QueueTimeoutMs cannot be negative.");
        }

        if (face.MinThreshold < 0 || face.MaxThreshold > 1 || face.MinThreshold >= face.MaxThreshold)
        {
            throw new InvalidOperationException(
                "Face:MinThreshold and Face:MaxThreshold must satisfy 0 <= MinThreshold < MaxThreshold <= 1.");
        }

        if (face.MatchThreshold < face.MinThreshold || face.MatchThreshold > face.MaxThreshold)
        {
            throw new InvalidOperationException(
                "Face:MatchThreshold must be within [Face:MinThreshold, Face:MaxThreshold].");
        }

        var enrollment = face.Enrollment;
        if (enrollment.MinImages < 1 || enrollment.MaxImages < enrollment.MinImages || enrollment.MaxImages > 10)
        {
            throw new InvalidOperationException(
                "Face:Enrollment MinImages/MaxImages must satisfy 1 <= MinImages <= MaxImages <= 10.");
        }

        if (enrollment.MinDetectionScore is < 0 or > 1 ||
            enrollment.MinFaceAreaRatio is < 0 or > 1 ||
            enrollment.MinPairwiseSimilarity is < -1 or > 1)
        {
            throw new InvalidOperationException(
                "Face:Enrollment quality thresholds must be in [0,1] (pairwise similarity in [-1,1]).");
        }

        if (images.MinBytes < 1 || images.MaxBytes < images.MinBytes || images.MaxBytes > 64 * 1024 * 1024)
        {
            throw new InvalidOperationException(
                "Images:MinBytes/MaxBytes must satisfy 1 <= MinBytes <= MaxBytes <= 64 MiB.");
        }

        if (images.MaxWidth < 1 || images.MaxHeight < 1 || images.MaxPixels < 1)
        {
            throw new InvalidOperationException("Images:MaxWidth, MaxHeight and MaxPixels must be positive.");
        }

        if (!limits.DisableRateLimiting &&
            (limits.VerifyRequestsPerSecond < 1 || limits.VerifyBurst < 1 ||
             limits.EnrollRequestsPerSecond < 1 || limits.EnrollBurst < 1 ||
             limits.AdminRequestsPerSecond < 1 || limits.AdminBurst < 1))
        {
            throw new InvalidOperationException(
                "Limits rates and bursts must be at least 1 unless Limits:DisableRateLimiting=true.");
        }

        if (limits.RequestTimeoutSeconds < 1)
        {
            throw new InvalidOperationException("Limits:RequestTimeoutSeconds must be at least 1.");
        }

        if (storage.CommandTimeoutSeconds < 1)
        {
            throw new InvalidOperationException("Storage:CommandTimeoutSeconds must be at least 1.");
        }

        if (security.ApiKeyCacheSeconds < 0)
        {
            throw new InvalidOperationException("Security:ApiKeyCacheSeconds cannot be negative.");
        }

        if (audit.QueueCapacity < 1 || audit.BatchSize < 1 || audit.FlushIntervalMs < 1)
        {
            throw new InvalidOperationException(
                "Audit:QueueCapacity, Audit:BatchSize and Audit:FlushIntervalMs must be at least 1.");
        }

        if (audit.VerificationSampleRate is < 0 or > 1)
        {
            throw new InvalidOperationException("Audit:VerificationSampleRate must be between 0 and 1.");
        }
    }

    private static void ValidateCommon(
        StorageOptions storage,
        SecurityOptions security,
        EngineOptions engine,
        FaceVerificationOptions face,
        ImageOptions images,
        LimitsOptions limits,
        AuditOptions audit,
        IHostEnvironment environment)
    {
        var production = !environment.IsDevelopment() && !environment.IsEnvironment("Testing");

        ValidateTuning(storage, security, engine, face, images, limits, audit);

        if (production && !string.Equals(storage.Mode, "Postgres", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Production requires Storage:Mode=Postgres.");
        }

        if (production && string.Equals(engine.Mode, "Mock", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The mock face engine is not permitted outside Development/Testing.");
        }

        if (production && !string.IsNullOrEmpty(security.AdminKey))
        {
            throw new InvalidOperationException("Security:AdminKey (plaintext) is not permitted in Production; use Security:AdminKeySha256.");
        }

        if (production && string.IsNullOrWhiteSpace(security.AdminKeySha256))
        {
            throw new InvalidOperationException("Security:AdminKeySha256 is required in Production.");
        }

        if (production &&
            string.Equals(engine.Mode, "Native", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(engine.Native.TempDirectory))
        {
            throw new InvalidOperationException(
                "Engine:Native:TempDirectory is required in Production; point it at an encrypted, size-limited tmpfs/emptyDir.");
        }

        if (security.Keys.Count == 0)
        {
            throw new InvalidOperationException("Security:Keys must define at least one KEK.");
        }

        if (!security.Keys.ContainsKey(security.CurrentKekVersion))
        {
            throw new InvalidOperationException("Security:CurrentKekVersion is missing from Security:Keys.");
        }

        foreach (var (version, value) in security.Keys)
        {
            if (Convert.FromBase64String(value).Length != 32)
            {
                throw new InvalidOperationException($"Security:Keys:{version} must be 32 bytes (base64).");
            }
        }

        if (Convert.FromBase64String(security.ApiKeyPepperBase64).Length < 32)
        {
            throw new InvalidOperationException("Security:ApiKeyPepperBase64 must be at least 32 bytes.");
        }

        if (string.Equals(storage.Mode, "Postgres", StringComparison.OrdinalIgnoreCase) &&
            Convert.FromBase64String(security.AuditHmacBase64).Length < 32)
        {
            throw new InvalidOperationException("Security:AuditHmacBase64 must be at least 32 bytes.");
        }
    }
}

/// <summary>Audit sink used when audit persistence is explicitly disabled.</summary>
public sealed class NullAuditSink : IAuditSink
{
    public ValueTask<bool> WriteAsync(Core.Models.AuditEvent auditEvent, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);
}
