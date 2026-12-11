using System.Diagnostics;
using FaceVerify.Api.Metrics;

namespace FaceVerify.Api.Http;

/// <summary>
/// Initializes the correlation id, writes defensive response headers and records request
/// latency. Runs first so every response, including errors, carries the same request id.
/// </summary>
public sealed class RequestContextMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, FaceVerifyMetrics metrics)
    {
        context.InitializeRequestContext();
        context.AddSecurityHeaders(context.Request.IsHttps);

        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            metrics.RecordRequest(FaceVerifyMetrics.RouteClass(context.Request.Path), context.Response.StatusCode, elapsed);
        }
    }
}
