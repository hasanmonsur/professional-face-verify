using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Math;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using FaceVerify.Core.Security;
using FaceVerify.Core.Verification;

namespace FaceVerify.Core.Services;

public sealed class VerificationService
{
    private readonly IFaceEngine _engine;
    private readonly ISubjectRepository _subjects;
    private readonly ITenantKeyProvider _keys;
    private readonly ITemplateTransformer _transformer;
    private readonly ITemplateCipher _cipher;
    private readonly IAuditSink _audit;
    private readonly IImageValidator _validator;
    private readonly FaceVerificationOptions _options;
    private readonly TimeProvider _clock;

    public VerificationService(
        IFaceEngine engine,
        ISubjectRepository subjects,
        ITenantKeyProvider keys,
        ITemplateTransformer transformer,
        ITemplateCipher cipher,
        IAuditSink audit,
        IImageValidator validator,
        FaceVerificationOptions options,
        TimeProvider clock)
    {
        _engine = engine;
        _subjects = subjects;
        _keys = keys;
        _transformer = transformer;
        _cipher = cipher;
        _audit = audit;
        _validator = validator;
        _options = options;
        _clock = clock;
    }

    public async Task<VerifyResult> VerifyAsync(TenantContext tenant, VerifyRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        if (!InputRules.IsValidExternalId(request.ExternalId))
        {
            throw FaceVerifyException.Invalid(ErrorCodes.InvalidRequest, "externalId is not valid.");
        }

        var threshold = VerificationPolicy.ResolveThreshold(request.Threshold, _options);
        var requireLiveness = request.RequireLiveness ?? _options.RequireLivenessOnVerify;
        var engine = _engine.Descriptor;

        if (requireLiveness && !engine.SupportsLiveness)
        {
            throw FaceVerifyException.Unavailable(
                ErrorCodes.LivenessUnavailable,
                "This deployment cannot enforce liveness for verification.");
        }

        var imageInfo = new ImageGuard(_validator).Validate(request.Image);
        var subject = await _subjects.GetAsync(tenant.TenantId, request.ExternalId, cancellationToken)
            .ConfigureAwait(false);

        if (subject is null)
        {
            throw FaceVerifyException.NotFound();
        }

        if (!string.Equals(subject.EngineId, engine.Id, StringComparison.Ordinal) ||
            subject.EmbeddingDim != engine.EmbeddingDimension)
        {
            throw FaceVerifyException.Conflict(
                ErrorCodes.TemplateEngineMismatch,
                "The stored template was produced by a different engine; re-enrollment is required.");
        }

        var keys = await _keys.GetAsync(tenant.TenantId, cancellationToken).ConfigureAwait(false);
        FaceObservation? observation = null;
        float[]? template = null;
        float[]? probe = null;

        try
        {
            if (subject.TransformVersion != keys.TransformVersion)
            {
                throw FaceVerifyException.Conflict(
                    ErrorCodes.TemplateRotationRequired,
                    "This subject must be re-enrolled after the tenant template key rotation.");
            }

            observation = await _engine.AnalyzeAsync(request.Image, imageInfo, requireLiveness, cancellationToken)
                .ConfigureAwait(false);

            if (requireLiveness && !observation.Liveness.Evaluated)
            {
                throw FaceVerifyException.Unavailable(
                    ErrorCodes.LivenessUnavailable,
                    "Liveness could not be evaluated for this image.");
            }

            var distance = 2f;
            if (observation.Embedding.Length == engine.EmbeddingDimension && observation.FaceCount == 1)
            {
                var aad = TemplateAad.Build(tenant.TenantId, subject.ExternalId, subject.EngineId, subject.TransformVersion);
                var encrypted = new EncryptedTemplate(subject.Ciphertext, subject.Nonce, subject.Tag, subject.EmbeddingDim);

                try
                {
                    template = _cipher.Decrypt(encrypted, keys.Dek, aad);
                }
                catch (CryptographicException ex)
                {
                    throw FaceVerifyException.Internal(
                        ErrorCodes.TemplateUnreadable,
                        "The stored template could not be authenticated.",
                        ex);
                }

                probe = _transformer.Transform(observation.Embedding, keys.TransformKey, keys.TransformVersion);
                var similarity = FaceMath.Cosine(template, probe);
                distance = (float)System.Math.Clamp(1.0 - similarity, 0.0, 2.0);
            }

            var decision = VerificationPolicy.Decide(
                distance,
                threshold,
                observation.FaceCount,
                observation.DetectionScore,
                observation.FaceAreaRatio,
                observation.Embedding.Length == engine.EmbeddingDimension,
                observation.Liveness,
                requireLiveness,
                _options.Enrollment);

            stopwatch.Stop();
            var result = new VerifyResult(
                decision.Verified,
                decision.Reason,
                (float)System.Math.Clamp(1.0 - distance, -1.0, 1.0),
                distance,
                threshold,
                decision.Confidence,
                observation.Liveness,
                subject.Id,
                subject.TemplateVersion,
                subject.EngineId,
                stopwatch.Elapsed.TotalMilliseconds);

            await _audit.WriteAsync(new AuditEvent(
                tenant.TenantId,
                AuditEventTypes.Verification,
                decision.Verified ? AuditOutcomes.Success : AuditOutcomes.Failure,
                subject.Id,
                subject.ExternalId,
                request.RequestId,
                request.ClientIp,
                request.UserAgent,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["reason"] = decision.Reason,
                    ["liveness"] = observation.Liveness.Evaluated
                        ? (observation.Liveness.Passed == true ? "passed" : "failed")
                        : "skipped",
                    ["engine"] = subject.EngineId,
                    ["latency_ms"] = result.LatencyMs.ToString("0", CultureInfo.InvariantCulture)
                },
                _clock.GetUtcNow()), cancellationToken).ConfigureAwait(false);

            return result;
        }
        finally
        {
            keys.Clear();
            FaceMath.Zero(template);
            FaceMath.Zero(probe);
            if (observation is not null)
            {
                FaceMath.Zero(observation.Embedding);
            }
        }
    }

    public async Task<VerifyDiagnose> DiagnoseAsync(
        TenantContext tenant,
        VerifyRequest request,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var blockers = new List<string>();
        var suggestions = new List<string>();

        if (!InputRules.IsValidExternalId(request.ExternalId))
        {
            throw FaceVerifyException.Invalid(ErrorCodes.InvalidRequest, "externalId is not valid.");
        }

        var threshold = VerificationPolicy.ResolveThreshold(request.Threshold, _options);
        var requireLiveness = request.RequireLiveness ?? _options.RequireLivenessOnVerify;
        var engine = _engine.Descriptor;
        var keys = await _keys.GetAsync(tenant.TenantId, cancellationToken).ConfigureAwait(false);

        if (requireLiveness && !engine.SupportsLiveness)
        {
            blockers.Add("Liveness is required by policy but this deployment cannot evaluate it.");
            suggestions.Add("Disable RequireLivenessOnVerify or deploy an engine that supports liveness (buffalo_l).");
        }

        var imageInfo = new ImageGuard(_validator).Validate(request.Image);
        var subject = await _subjects.GetAsync(tenant.TenantId, request.ExternalId, cancellationToken)
            .ConfigureAwait(false);

        FaceObservation? observation = null;
        float[]? template = null;
        float[]? probe = null;
        DistanceBreakdownResult? distance = null;
        bool templateReadable = false;
        bool engineCompatible = false;
        int? subjectTransformVersion = null;

        try
        {
            if (subject is null)
            {
                blockers.Add("No enrollment found for this externalId under the calling tenant.");
                suggestions.Add("Enroll the subject first, or check the externalId and tenant API key.");
            }

            if (subject is not null)
            {
                subjectTransformVersion = subject.TransformVersion;
                engineCompatible = string.Equals(subject.EngineId, engine.Id, StringComparison.Ordinal)
                    && subject.EmbeddingDim == engine.EmbeddingDimension;

                if (!engineCompatible)
                {
                    blockers.Add($"Stored template was produced by '{subject.EngineId}' (dim {subject.EmbeddingDim}); " +
                        $"current engine is '{engine.Id}' (dim {engine.EmbeddingDimension}).");
                    suggestions.Add("Re-enroll this subject with the current engine so templates match.");
                }

                if (subject.TransformVersion != keys.TransformVersion)
                {
                    blockers.Add("Template transform version is outdated; re-enrollment is required after key rotation.");
                    suggestions.Add("Re-enroll the subject or rotate the tenant template key back.");
                }

                if (engineCompatible && subject.TransformVersion == keys.TransformVersion)
                {
                    var aad = TemplateAad.Build(tenant.TenantId, subject.ExternalId, subject.EngineId, subject.TransformVersion);
                    var encrypted = new EncryptedTemplate(subject.Ciphertext, subject.Nonce, subject.Tag, subject.EmbeddingDim);

                    try
                    {
                        template = _cipher.Decrypt(encrypted, keys.Dek, aad);
                        templateReadable = true;
                    }
                    catch (CryptographicException)
                    {
                        blockers.Add("Stored template could not be authenticated (tampered or corrupt).");
                        suggestions.Add("Re-enroll the subject to regenerate the template.");
                    }
                }
            }

            observation = await _engine.AnalyzeAsync(request.Image, imageInfo, requireLiveness, cancellationToken)
                .ConfigureAwait(false);

            var hasEmbedding = observation.Embedding.Length > 0;

            if (requireLiveness && !observation.Liveness.Evaluated)
            {
                blockers.Add("Liveness could not be evaluated for this image.");
                suggestions.Add("Use an image with a clear, live face; check that the engine supports liveness.");
            }

            if (observation.FaceCount == 0)
            {
                blockers.Add("No face detected in the probe image.");
                suggestions.Add("Use a frontal, well-lit image with a single, unobstructed face.");
            }
            else if (observation.FaceCount > 1)
            {
                blockers.Add($"Multiple faces detected ({observation.FaceCount}); 1:1 verification requires exactly one.");
                suggestions.Add("Crop to a single face or use an image with only one person.");
            }

            if (!hasEmbedding ||
                observation.DetectionScore < _options.Enrollment.MinDetectionScore ||
                observation.FaceAreaRatio < _options.Enrollment.MinFaceAreaRatio)
            {
                var reasons = new List<string>();
                if (!hasEmbedding) reasons.Add("no usable embedding");
                if (observation.DetectionScore < _options.Enrollment.MinDetectionScore)
                    reasons.Add($"detection score {observation.DetectionScore:0.00} below minimum {_options.Enrollment.MinDetectionScore:0.00}");
                if (observation.FaceAreaRatio < _options.Enrollment.MinFaceAreaRatio)
                    reasons.Add($"face area ratio {observation.FaceAreaRatio:P2} below minimum {_options.Enrollment.MinFaceAreaRatio:P2}");
                blockers.Add("Probe image quality is too low: " + string.Join(", ", reasons) + ".");
                suggestions.Add("Use a higher-resolution, in-focus image where the face occupies more of the frame.");
            }

            if (templateReadable && template is { Length: > 0 } && hasEmbedding && observation.Embedding.Length == engine.EmbeddingDimension)
            {
                probe = _transformer.Transform(observation.Embedding, keys.TransformKey, keys.TransformVersion);
                var similarity = FaceMath.Cosine(template, probe);
                var dist = (float)System.Math.Clamp(1.0 - similarity, 0.0, 2.0);
                var within = dist <= threshold;
                var confidence = VerificationPolicy.Confidence(dist, threshold);

                distance = new DistanceBreakdownResult(
                    (float)System.Math.Clamp(1.0 - dist, -1.0, 1.0),
                    dist,
                    threshold,
                    within,
                    confidence,
                    true);

                if (!within)
                {
                    var gap = dist - threshold;
                    blockers.Add($"Similarity {(1.0f - dist):0.000} is below required {(1.0f - threshold):0.000} " +
                        $"(gap {gap:0.000}).");
                    if (gap < 0.05f)
                    {
                        suggestions.Add("The probe is close to the threshold; consider retaking the photo or slightly raising Face:MatchThreshold.");
                    }
                    else
                    {
                        suggestions.Add("The probe appears to be a different person or a very different pose; re-enroll with varied images or verify the subject identity.");
                    }
                }
                else
                {
                    suggestions.Add("Verification should pass; check that liveness (if required) is also satisfied.");
                }
            }
            else if (subject is not null && templateReadable == false && engineCompatible)
            {
                suggestions.Add("Template could not be decrypted; distance cannot be computed until the template is restored.");
            }

            var livenessSatisfied = !requireLiveness || (observation.Liveness.Evaluated && observation.Liveness.Passed == true);

            var verified = distance?.WithinThreshold == true
                && observation.FaceCount == 1
                && hasEmbedding
                && observation.DetectionScore >= _options.Enrollment.MinDetectionScore
                && observation.FaceAreaRatio >= _options.Enrollment.MinFaceAreaRatio
                && livenessSatisfied;

            string reason;
            if (verified)
            {
                reason = MatchReasons.Match;
            }
            else if (subject is null)
            {
                reason = MatchReasons.SubjectNotFound;
            }
            else if (distance is { WithinThreshold: false })
            {
                reason = MatchReasons.ThresholdExceeded;
            }
            else if (blockers.Count > 0)
            {
                reason = blockers[0];
            }
            else
            {
                reason = MatchReasons.ThresholdExceeded;
            }

            stopwatch.Stop();

            return new VerifyDiagnose(
                request.RequestId ?? string.Empty,
                request.ExternalId,
                SubjectFound: subject is not null,
                SubjectEngineId: subject?.EngineId,
                SubjectEmbeddingDim: subject?.EmbeddingDim,
                SubjectTransformVersion: subjectTransformVersion,
                CurrentTransformVersion: keys.TransformVersion,
                EngineCompatible: engineCompatible,
                TemplateReadable: templateReadable,
                ProbeAnalysis: new FaceAnalysisResult(
                    observation.FaceCount,
                    observation.DetectionScore,
                    observation.FaceAreaRatio,
                    hasEmbedding,
                    observation.Embedding.Length == engine.EmbeddingDimension ? observation.Embedding.Length : null,
                    observation.Liveness.Evaluated,
                    observation.Liveness.Passed,
                    observation.Liveness.Score,
                    observation.Liveness.Reason,
                    stopwatch.Elapsed.TotalMilliseconds),
                Distance: distance,
                Decision: new DecisionFactorsResult(
                    verified,
                    reason,
                    blockers.ToArray(),
                    requireLiveness,
                    livenessSatisfied),
                Suggestions: suggestions.ToArray());
        }
        finally
        {
            keys.Clear();
            FaceMath.Zero(template);
            FaceMath.Zero(probe);
            if (observation is not null)
            {
                FaceMath.Zero(observation.Embedding);
            }
        }
    }
}

