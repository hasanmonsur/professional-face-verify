using FaceVerify.Api.Http;
using FaceVerify.Api.Metrics;
using FaceVerify.Core.Abstractions;

namespace FaceVerify.Api.Endpoints;

public static class MetricsEndpoints
{
    public static IEndpointRouteBuilder MapMetricsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/metrics", GetMetrics)
            .WithTags("Operations")
            .WithName("Metrics")
            .WithSummary("Prometheus text exposition. Requires the operator admin key.")
            .WithMetadata(new AdminRequirement())
            .Produces(StatusCodes.Status200OK, contentType: "text/plain")
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status401Unauthorized);

        return app;
    }

    private static IResult GetMetrics(
        IFaceEngine engine,
        IServiceProvider services,
        FaceVerifyMetrics metrics)
        => Results.Text(
            metrics.Render(engine.Descriptor, services),
            "text/plain; version=0.0.4; charset=utf-8");
}
