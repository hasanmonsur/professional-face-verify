using System.Diagnostics;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Math;
using FaceVerify.Core.Models;
using FaceVerify.Core.Security;

namespace FaceVerify.Core.Services;

public sealed class LivenessService
{
    private readonly IFaceEngine _engine;
    private readonly IImageValidator _validator;
    private readonly IAuditSink _audit;
    private readonly TimeProvider _clock;

    public LivenessService(IFaceEngine engine, IImageValidator validator, IAuditSink audit, TimeProvider clock)
    {
        _engine = engine;
        _validator = validator;
        _audit = audit;
        _clock = clock;
    }

    public async Task<LivenessCheckResult> CheckAsync(TenantContext tenant, LivenessRequest request, CancellationToken cancellationToken)
    {
        if (!_engine.Descriptor.SupportsLiveness)
        {
            throw FaceVerifyException.Unavailable(
                ErrorCodes.LivenessUnavailable,
                "This deployment does not provide an anti-spoofing model.");
        }

        var imageInfo = new ImageGuard(_validator).Validate(request.Image);
        var stopwatch = Stopwatch.StartNew();
        var observation = await _engine.AnalyzeAsync(request.Image, imageInfo, runLiveness: true, cancellationToken)
            .ConfigureAwait(false);
        stopwatch.Stop();

        try
        {
            if (!observation.Liveness.Evaluated)
            {
                throw FaceVerifyException.Unavailable(
                    ErrorCodes.LivenessUnavailable,
                    "Liveness could not be evaluated for this image.");
            }

            var passed = observation.Liveness.Passed == true;
            var result = new LivenessCheckResult(
                true,
                passed,
                observation.Liveness.Score,
                observation.Liveness.Reason,
                stopwatch.Elapsed.TotalMilliseconds);

            await _audit.WriteAsync(new AuditEvent(
                tenant.TenantId,
                AuditEventTypes.LivenessCheck,
                passed ? AuditOutcomes.Success : AuditOutcomes.Failure,
                null,
                null,
                request.RequestId,
                request.ClientIp,
                request.UserAgent,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["passed"] = passed ? "true" : "false"
                },
                _clock.GetUtcNow()), cancellationToken).ConfigureAwait(false);

            return result;
        }
        finally
        {
            FaceMath.Zero(observation.Embedding);
        }
    }
}

