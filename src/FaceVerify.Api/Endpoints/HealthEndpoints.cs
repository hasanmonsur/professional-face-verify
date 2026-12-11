using FaceVerify.Api.Contracts;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Models;

namespace FaceVerify.Api.Endpoints;

public static class HealthEndpoints
{
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health/live", Live)
            .WithTags("Health")
            .WithName("LivenessProbe")
            .WithSummary("Process liveness probe. Does not touch dependencies.")
            .AllowAnonymous()
            .Produces<HealthResponse>(StatusCodes.Status200OK);

        app.MapGet("/health/ready", Ready)
            .WithTags("Health")
            .WithName("ReadinessProbe")
            .WithSummary("Readiness probe. Verifies the storage dependency.")
            .AllowAnonymous()
            .Produces<HealthResponse>(StatusCodes.Status200OK)
            .Produces<HealthResponse>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/health", Ready)
            .WithTags("Health")
            .WithName("Health")
            .AllowAnonymous()
            .ExcludeFromDescription();

        return app;
    }

    private static IResult Live(IFaceEngine engine)
        => Results.Ok(new HealthResponse(
            "live",
            "faceverify",
            "process",
            engine.Descriptor.Id,
            DateTimeOffset.UtcNow));

    private static async Task<IResult> Ready(
        IReadinessProbe probe,
        IFaceEngine engine,
        CancellationToken cancellationToken)
    {
        var (ready, detail) = await probe.CheckAsync(cancellationToken).ConfigureAwait(false);
        var body = new HealthResponse(
            ready ? "ready" : "degraded",
            "faceverify",
            detail,
            engine.Descriptor.Id,
            DateTimeOffset.UtcNow);

        return ready
            ? Results.Ok(body)
            : Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}
