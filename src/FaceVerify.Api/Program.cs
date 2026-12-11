using FaceVerify.Api.Contracts;
using FaceVerify.Api.Endpoints;
using FaceVerify.Api.Http;
using FaceVerify.Api.Metrics;
using FaceVerify.Core.Options;
using FaceVerify.Infrastructure;
using FaceVerify.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

var imageOptions = builder.Configuration.GetSection(ImageOptions.SectionName).Get<ImageOptions>() ?? new ImageOptions();
var faceOptions = builder.Configuration.GetSection(FaceVerificationOptions.SectionName).Get<FaceVerificationOptions>()
    ?? new FaceVerificationOptions();
var limitOptions = builder.Configuration.GetSection(LimitsOptions.SectionName).Get<LimitsOptions>() ?? new LimitsOptions();

var maxRequestBodyBytes = (long)imageOptions.MaxBytes * Math.Max(1, faceOptions.Enrollment.MaxImages) + (1024 * 1024);

// Opt-in only: trusting X-Forwarded-* from an arbitrary caller lets a direct client spoof its
// source IP. Enable this only when the API is reachable exclusively through a trusted ingress.
var trustForwardedHeaders = builder.Configuration.GetValue("Http:TrustForwardedHeaders", false);
if (trustForwardedHeaders)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        // The ingress address is dynamic in Kubernetes. NetworkPolicy/ingress-only exposure is
        // the trust boundary; increase ForwardLimit or add KnownProxies for multi-hop setups.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
    });
}

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.AllowSynchronousIO = false;
    options.Limits.MaxRequestBodySize = maxRequestBodyBytes;
    options.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
    options.Limits.MaxRequestHeaderCount = 100;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
    options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(75);
    options.Limits.MinRequestBodyDataRate = null;
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxRequestBodyBytes;
    options.MultipartHeadersLengthLimit = 16 * 1024;
    options.ValueLengthLimit = 64 * 1024;
    options.MemoryBufferThreshold = 64 * 1024;
});

builder.Services.AddFaceVerifyInfrastructure(builder.Configuration, builder.Environment);
builder.Services.AddSingleton<FaceVerifyMetrics>();
builder.Services.AddSingleton<TokenBucketRateLimiter>();

builder.Services.AddRequestTimeouts(options =>
{
    options.DefaultPolicy = new RequestTimeoutPolicy
    {
        Timeout = TimeSpan.FromSeconds(Math.Max(5, limitOptions.RequestTimeoutSeconds)),
        TimeoutStatusCode = StatusCodes.Status504GatewayTimeout,
        WriteTimeoutResponse = async context =>
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(
                new ErrorResponse(new ErrorBody(
                    "request_timeout",
                    "The request exceeded the server time limit.",
                    context.GetRequestId()))).ConfigureAwait(false);
        }
    };
});

builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "FaceVerify API";
        document.Info.Version = "v1";
        document.Info.Description =
            "Face enrollment, 1:1 verification and anti-spoofing. " +
            "Authenticate with Authorization: Bearer <api key>; administrative routes use X-Admin-Key.";
        return Task.CompletedTask;
    });
});

var app = builder.Build();

var migrateOnly = args.Any(static arg => string.Equals(arg, "--migrate-only", StringComparison.Ordinal));
if (migrateOnly)
{
    var migrationInitializer = app.Services.GetService<PostgresDatabaseInitializer>()
        ?? throw new InvalidOperationException("--migrate-only requires Storage:Mode=Postgres.");
    await migrationInitializer.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
    return;
}

var storage = app.Services.GetRequiredService<StorageOptions>();
if (storage.AutoMigrate && app.Services.GetService<PostgresDatabaseInitializer>() is { } initializer)
{
    await initializer.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
}

if (trustForwardedHeaders)
{
    app.UseForwardedHeaders();
}

app.UseMiddleware<RequestContextMiddleware>();
app.UseRequestTimeouts();
app.UseMiddleware<ApiExceptionMiddleware>();
app.UseRouting();
app.UseMiddleware<ApiAuthenticationMiddleware>();
app.UseMiddleware<RateLimitMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapSubjectEndpoints();
app.MapVerificationEndpoints();
app.MapAdminEndpoints();
app.MapHealthEndpoints();
app.MapMetricsEndpoints();

app.MapGet("/", () => Results.Ok(new { service = "faceverify", status = "ok" }))
    .AllowAnonymous()
    .ExcludeFromDescription();

app.Run();

/// <summary>Exposed so integration tests can host the API with <c>WebApplicationFactory</c>.</summary>
public partial class Program;
