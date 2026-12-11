using FaceVerify.Api.Http;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using FaceVerify.Core.Security;

namespace FaceVerify.Api.Endpoints;

public static class VerificationEndpoints
{
    public static IEndpointRouteBuilder MapVerificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1")
            .WithTags("Verification");

        group.MapPost("/verify", VerifyAsync)
            .WithName("VerifyFace")
            .WithSummary("Compare a probe image with the stored template of one subject (1:1).")
            .WithMetadata(new ScopeRequirement(Scopes.Verify))
            .WithMetadata(new RateLimitRequirement(LimitClass.Verify))
            .Produces<Contracts.VerifyResponse>(StatusCodes.Status200OK)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status413PayloadTooLarge)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status415UnsupportedMediaType)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/verify/diagnose", DiagnoseAsync)
            .WithName("DiagnoseVerify")
            .WithSummary("Returns a detailed breakdown of why a verification decision was made, without changing state.")
            .WithMetadata(new ScopeRequirement(Scopes.Verify))
            .WithMetadata(new RateLimitRequirement(LimitClass.Verify))
            .Produces<Contracts.VerifyDiagnoseResponse>(StatusCodes.Status200OK)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status413PayloadTooLarge)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status415UnsupportedMediaType)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/liveness", LivenessAsync)
            .WithName("CheckLiveness")
            .WithSummary("Run the anti-spoofing model against a single image.")
            .WithMetadata(new ScopeRequirement(Scopes.Verify))
            .WithMetadata(new RateLimitRequirement(LimitClass.Verify))
            .Produces<Contracts.LivenessOnlyResponse>(StatusCodes.Status200OK)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status413PayloadTooLarge)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status415UnsupportedMediaType)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    private static async Task<IResult> VerifyAsync(
        HttpContext context,
        Core.Services.VerificationService service,
        Core.Options.ImageOptions imageOptions,
        IHostEnvironment environment,
        Metrics.FaceVerifyMetrics metrics,
        CancellationToken cancellationToken)
    {
        var dev = DevFlags.Read(context, environment);
        await using var multipart = await MultipartReader.ReadAsync(
            context.Request,
            "image",
            1,
            1,
            imageOptions,
            cancellationToken).ConfigureAwait(false);

        var image = multipart.Images[0];
        var request = new VerifyRequest(
            MultipartReader.RequiredString(multipart.Form, "externalId", InputRules.MaxExternalIdLength) ?? string.Empty,
            new ImagePayload(image.Bytes, image.ContentType, dev.Persona, dev.Liveness, dev.FaceCount),
            MultipartReader.NullableFloat(multipart.Form, "threshold"),
            ReadNullableBool(multipart.Form, "requireLiveness"),
            context.GetRequestId(),
            context.GetClientIp(),
            context.GetUserAgent());

        var result = await service.VerifyAsync(context.GetTenant(), request, cancellationToken).ConfigureAwait(false);
        metrics.RecordOutcome(result.Verified ? "verify_match" : "verify_no_match");

        return Results.Ok(new Contracts.VerifyResponse(
            context.GetRequestId(),
            result.Verified,
            result.Reason,
            result.Similarity,
            result.Distance,
            result.Threshold,
            result.Confidence,
            new Contracts.LivenessResponse(
                result.Liveness.Evaluated,
                result.Liveness.Passed == true,
                result.Liveness.Score,
                result.Liveness.Reason,
                0),
            result.SubjectId,
            result.TemplateVersion,
            result.EngineId,
            result.LatencyMs));
    }

    private static async Task<IResult> DiagnoseAsync(
        HttpContext context,
        Core.Services.VerificationService service,
        Core.Options.ImageOptions imageOptions,
        IHostEnvironment environment,
        CancellationToken cancellationToken)
    {
        var dev = DevFlags.Read(context, environment);
        await using var multipart = await MultipartReader.ReadAsync(
            context.Request,
            "image",
            1,
            1,
            imageOptions,
            cancellationToken).ConfigureAwait(false);

        var image = multipart.Images[0];
        var request = new Core.Models.VerifyRequest(
            MultipartReader.RequiredString(multipart.Form, "externalId", InputRules.MaxExternalIdLength) ?? string.Empty,
            new ImagePayload(image.Bytes, image.ContentType, dev.Persona, dev.Liveness, dev.FaceCount),
            MultipartReader.NullableFloat(multipart.Form, "threshold"),
            ReadNullableBool(multipart.Form, "requireLiveness"),
            context.GetRequestId(),
            context.GetClientIp(),
            context.GetUserAgent());

        var diagnose = await service.DiagnoseAsync(context.GetTenant(), request, cancellationToken)
            .ConfigureAwait(false);

        return Results.Ok(new Contracts.VerifyDiagnoseResponse(
            diagnose.RequestId,
            diagnose.ExternalId,
            diagnose.SubjectFound,
            diagnose.SubjectEngineId,
            diagnose.SubjectEmbeddingDim,
            diagnose.SubjectTransformVersion,
            diagnose.CurrentTransformVersion,
            diagnose.EngineCompatible,
            diagnose.TemplateReadable,
            new Contracts.FaceAnalysis(
                diagnose.ProbeAnalysis.FaceCount,
                diagnose.ProbeAnalysis.DetectionScore,
                diagnose.ProbeAnalysis.FaceAreaRatio,
                diagnose.ProbeAnalysis.EmbeddingPresent,
                diagnose.ProbeAnalysis.EmbeddingDim,
                diagnose.ProbeAnalysis.LivenessEvaluated,
                diagnose.ProbeAnalysis.LivenessPassed,
                diagnose.ProbeAnalysis.LivenessScore,
                diagnose.ProbeAnalysis.LivenessReason,
                diagnose.ProbeAnalysis.LatencyMs),
            diagnose.Distance is { } d
                ? new Contracts.DistanceBreakdown(
                    d.Similarity,
                    d.Distance,
                    d.Threshold,
                    d.WithinThreshold,
                    d.Confidence,
                    d.TemplateDecrypted)
                : null,
            new Contracts.DecisionFactors(
                diagnose.Decision.Verified,
                diagnose.Decision.Reason,
                diagnose.Decision.Blockers,
                diagnose.Decision.RequireLiveness,
                diagnose.Decision.LivenessSatisfied),
            diagnose.Suggestions));
    }

    private static async Task<IResult> LivenessAsync(
        HttpContext context,
        Core.Services.LivenessService service,
        Core.Options.ImageOptions imageOptions,
        IHostEnvironment environment,
        Metrics.FaceVerifyMetrics metrics,
        CancellationToken cancellationToken)
    {
        var dev = DevFlags.Read(context, environment);
        await using var multipart = await MultipartReader.ReadAsync(
            context.Request,
            "image",
            1,
            1,
            imageOptions,
            cancellationToken).ConfigureAwait(false);

        var image = multipart.Images[0];
        var result = await service.CheckAsync(
            context.GetTenant(),
            new LivenessRequest(
                new ImagePayload(image.Bytes, image.ContentType, dev.Persona, dev.Liveness, dev.FaceCount),
                context.GetRequestId(),
                context.GetClientIp(),
                context.GetUserAgent()),
            cancellationToken).ConfigureAwait(false);

        metrics.RecordOutcome(result.Passed ? "liveness_pass" : "liveness_fail");
        return Results.Ok(new Contracts.LivenessOnlyResponse(
            context.GetRequestId(),
            result.Passed,
            result.Score,
            result.Reason,
            result.LatencyMs));
    }

    private static bool? ReadNullableBool(IFormCollection form, string name)
        => bool.TryParse(form[name].ToString(), out var value) ? value : null;
}
