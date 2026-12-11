using System.Globalization;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Math;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using FaceVerify.Core.Security;

namespace FaceVerify.Core.Services;

public sealed class EnrollmentService
{
    private readonly IFaceEngine _engine;
    private readonly ITenantKeyProvider _keys;
    private readonly ITemplateTransformer _transformer;
    private readonly ITemplateCipher _cipher;
    private readonly ISubjectRepository _subjects;
    private readonly IAuditSink _audit;
    private readonly IImageValidator _validator;
    private readonly FaceVerificationOptions _options;
    private readonly TimeProvider _clock;

    public EnrollmentService(
        IFaceEngine engine,
        ITenantKeyProvider keys,
        ITemplateTransformer transformer,
        ITemplateCipher cipher,
        ISubjectRepository subjects,
        IAuditSink audit,
        IImageValidator validator,
        FaceVerificationOptions options,
        TimeProvider clock)
    {
        _engine = engine;
        _keys = keys;
        _transformer = transformer;
        _cipher = cipher;
        _subjects = subjects;
        _audit = audit;
        _validator = validator;
        _options = options;
        _clock = clock;
    }

    public async Task<EnrollmentResult> EnrollAsync(TenantContext tenant, EnrollmentRequest request, CancellationToken cancellationToken)
    {
        ValidateRequest(request);

        var enrollment = _options.Enrollment;
        var engine = _engine.Descriptor;
        if (enrollment.RequireLiveness && !engine.SupportsLiveness)
        {
            throw FaceVerifyException.Unavailable(
                ErrorCodes.LivenessUnavailable,
                "This deployment cannot enforce liveness during enrollment.");
        }

        var keys = await _keys.GetAsync(tenant.TenantId, cancellationToken).ConfigureAwait(false);
        var observations = new List<FaceObservation>(request.Images.Count);
        float[]? centroid = null;
        float[]? transformed = null;

        try
        {
            var guard = new ImageGuard(_validator);
            foreach (var image in request.Images)
            {
                var info = guard.Validate(image);
                var observation = await _engine.AnalyzeAsync(image, info, enrollment.RequireLiveness, cancellationToken)
                    .ConfigureAwait(false);
                ValidateObservation(observation, engine, enrollment);
                observations.Add(observation);
            }

            var embeddings = observations.Select(static o => o.Embedding).ToArray();
            var minimumSimilarity = FaceMath.MinimumPairwiseSimilarity(embeddings);
            if (minimumSimilarity < enrollment.MinPairwiseSimilarity)
            {
                throw FaceVerifyException.Unprocessable(
                    ErrorCodes.LowQuality,
                    "The enrollment images do not appear to contain the same person.");
            }

            centroid = FaceMath.Centroid(embeddings);
            transformed = _transformer.Transform(centroid, keys.TransformKey, keys.TransformVersion);

            var now = _clock.GetUtcNow();
            var subjectId = Guid.CreateVersion7();
            var quality = observations.Average(static o => (double)o.DetectionScore);
            var subject = new SubjectRecord
            {
                Id = subjectId,
                TenantId = tenant.TenantId,
                ExternalId = request.ExternalId,
                DisplayName = InputRules.NormalizeDisplayName(request.DisplayName),
                EmbeddingDim = engine.EmbeddingDimension,
                EngineId = engine.Id,
                TransformVersion = keys.TransformVersion,
                TemplateVersion = 1,
                Quality = (float)System.Math.Round(quality, 4),
                ImagesCount = observations.Count,
                ConsentAt = now,
                ConsentVersion = request.ConsentVersion,
                CreatedAt = now,
                UpdatedAt = now
            };

            var aad = TemplateAad.Build(tenant.TenantId, request.ExternalId, engine.Id, keys.TransformVersion);
            var encrypted = _cipher.Encrypt(transformed, keys.Dek, aad);
            subject.Ciphertext = encrypted.Ciphertext;
            subject.Nonce = encrypted.Nonce;
            subject.Tag = encrypted.Tag;

            var stored = await _subjects.UpsertAsync(subject, request.Replace, cancellationToken)
                .ConfigureAwait(false);
            if (stored is null)
            {
                throw FaceVerifyException.Conflict(
                    ErrorCodes.SubjectExists,
                    "A subject with this external id already exists. Re-send with replace=true to re-enroll.");
            }

            subject.Id = stored.SubjectId;
            subject.TemplateVersion = stored.TemplateVersion;
            subject.CreatedAt = stored.CreatedAt;
            var replaced = stored.TemplateVersion > 1;

            await _audit.WriteAsync(new AuditEvent(
                tenant.TenantId,
                replaced ? AuditEventTypes.SubjectReenrolled : AuditEventTypes.SubjectEnrolled,
                AuditOutcomes.Success,
                subject.Id,
                subject.ExternalId,
                request.RequestId,
                request.ClientIp,
                request.UserAgent,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["images"] = subject.ImagesCount.ToString(CultureInfo.InvariantCulture),
                    ["quality"] = subject.Quality.ToString("0.###", CultureInfo.InvariantCulture),
                    ["replaced"] = replaced ? "true" : "false"
                },
                now), cancellationToken).ConfigureAwait(false);

            return new EnrollmentResult(
                subject.Id,
                subject.ExternalId,
                subject.DisplayName,
                subject.ImagesCount,
                subject.Quality,
                subject.TemplateVersion,
                engine.Id,
                subject.CreatedAt,
                subject.UpdatedAt,
                replaced);
        }
        finally
        {
            keys.Clear();
            FaceMath.Zero(centroid);
            FaceMath.Zero(transformed);
            foreach (var observation in observations)
            {
                FaceMath.Zero(observation.Embedding);
            }
        }
    }

    private static void ValidateObservation(FaceObservation observation, EngineDescriptor engine, EnrollmentOptions options)
    {
        if (observation.FaceCount == 0)
        {
            throw FaceVerifyException.Unprocessable(ErrorCodes.NoFace, "No face was detected in one of the images.");
        }

        if (observation.FaceCount > 1)
        {
            throw FaceVerifyException.Unprocessable(
                ErrorCodes.MultipleFaces,
                "Each enrollment image must contain exactly one face.");
        }

        if (observation.DetectionScore < options.MinDetectionScore ||
            observation.FaceAreaRatio < options.MinFaceAreaRatio ||
            observation.Embedding.Length != engine.EmbeddingDimension)
        {
            throw FaceVerifyException.Unprocessable(
                ErrorCodes.LowQuality,
                "One of the images is too low quality for enrollment. Use a larger, sharper, front-facing photo.");
        }

        if (options.RequireLiveness)
        {
            if (!observation.Liveness.Evaluated)
            {
                throw FaceVerifyException.Unavailable(
                    ErrorCodes.LivenessUnavailable,
                    "Liveness could not be evaluated for one of the images.");
            }

            if (observation.Liveness.Passed != true)
            {
                throw FaceVerifyException.Unprocessable(
                    ErrorCodes.LivenessFailed,
                    "A spoofed face was detected in one of the enrollment images.");
            }
        }
    }

    private static void ValidateRequest(EnrollmentRequest request)
    {
        if (!InputRules.IsValidExternalId(request.ExternalId))
        {
            throw FaceVerifyException.Invalid(
                ErrorCodes.InvalidRequest,
                "externalId must be 1-128 characters: letters, digits, '.', '_', ':', '@', '/' or '-'.");
        }

        if (!request.Consent)
        {
            throw FaceVerifyException.Invalid(
                ErrorCodes.ConsentRequired,
                "Enrollment requires explicit biometric consent (consent=true).");
        }

        if (!InputRules.IsValidConsentVersion(request.ConsentVersion))
        {
            throw FaceVerifyException.Invalid(ErrorCodes.InvalidRequest, "consentVersion is required (max 64 characters).");
        }
    }
}

