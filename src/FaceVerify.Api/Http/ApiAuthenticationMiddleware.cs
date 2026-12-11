using Microsoft.AspNetCore.Authorization;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;

namespace FaceVerify.Api.Http;

/// <summary>Marks an endpoint as requiring a valid tenant API key with the given scope.</summary>
public sealed class ScopeRequirement(string scope)
{
    public string Scope { get; } = scope;
}

/// <summary>Marks an endpoint as requiring the operator admin key.</summary>
public sealed class AdminRequirement;

public enum LimitClass
{
    Verify,
    Enroll,
    Admin
}

/// <summary>Selects the per-caller token bucket applied to an endpoint.</summary>
public sealed record RateLimitRequirement(LimitClass Class);

/// <summary>
/// Authenticates API keys and the admin key from endpoint metadata. Authorization is
/// declared by attributes rather than hard-coded paths so new endpoints are protected
/// by default: any <c>/v1</c> route without metadata is rejected.
/// </summary>
public sealed class ApiAuthenticationMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        IApiKeyAuthenticator apiKeys,
        IAdminKeyValidator adminKeys)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (endpoint.Metadata.GetMetadata<AdminRequirement>() is not null)
        {
            var adminKey = context.Request.Headers["X-Admin-Key"].ToString();
            if (!adminKeys.IsValid(adminKey))
            {
                throw new FaceVerifyException(
                    ErrorCodes.Unauthorized,
                    "A valid admin key is required in the X-Admin-Key header.",
                    StatusCodes.Status401Unauthorized);
            }

            context.Items[ApiContext.AdminItem] = true;
            await next(context).ConfigureAwait(false);
            return;
        }

        var requirement = endpoint.Metadata.GetMetadata<ScopeRequirement>();
        if (requirement is null)
        {
            // Business routes must never be implicitly anonymous.
            if (context.Request.Path.StartsWithSegments("/v1"))
            {
                throw new FaceVerifyException(
                    ErrorCodes.Unauthorized,
                    "This endpoint requires authentication.",
                    StatusCodes.Status401Unauthorized);
            }

            await next(context).ConfigureAwait(false);
            return;
        }

        var tenant = await apiKeys.AuthenticateAsync(ReadPresentedKey(context.Request), context.RequestAborted)
            .ConfigureAwait(false);
        if (tenant is null)
        {
            throw new FaceVerifyException(
                ErrorCodes.Unauthorized,
                "A valid API key is required in the Authorization: Bearer header.",
                StatusCodes.Status401Unauthorized);
        }

        if (!tenant.HasScope(requirement.Scope))
        {
            throw FaceVerifyException.Forbidden(
                $"The API key is missing the required '{requirement.Scope}' scope.");
        }

        context.Items[ApiContext.TenantItem] = tenant;
        await next(context).ConfigureAwait(false);
    }

    private static string? ReadPresentedKey(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(header) &&
            header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return header["Bearer ".Length..].Trim();
        }

        var apiKey = request.Headers["X-Api-Key"].ToString();
        return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
    }
}

/// <summary>
/// Per-process token bucket limiter. Keys on the tenant id for API traffic and on the
/// client address for admin traffic. Distributed limiting is a documented scale-out step.
/// </summary>
public sealed class RateLimitMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        TokenBucketRateLimiter limiter,
        Core.Options.LimitsOptions limits)
    {
        var endpoint = context.GetEndpoint();
        var requirement = endpoint?.Metadata.GetMetadata<RateLimitRequirement>();
        if (requirement is null || limits.DisableRateLimiting)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var (rate, burst, key) = requirement.Class switch
        {
            LimitClass.Verify => (
                limits.VerifyRequestsPerSecond,
                limits.VerifyBurst,
                TenantBucket(context, "verify")),
            LimitClass.Enroll => (
                limits.EnrollRequestsPerSecond,
                limits.EnrollBurst,
                TenantBucket(context, "enroll")),
            _ => (
                limits.AdminRequestsPerSecond,
                limits.AdminBurst,
                "admin:" + (context.GetClientIp() ?? "unknown"))
        };

        if (!limiter.TryAcquire(key, rate, burst, out var retryAfterSeconds))
        {
            context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            throw new FaceVerifyException(
                ErrorCodes.RateLimited,
                "Too many requests. Retry after the interval in the Retry-After header.",
                StatusCodes.Status429TooManyRequests);
        }

        await next(context).ConfigureAwait(false);
    }

    private static string TenantBucket(HttpContext context, string kind)
    {
        var tenant = context.Items[ApiContext.TenantItem] as TenantContext;
        return tenant is null ? $"{kind}:ip:{context.GetClientIp()}" : $"{kind}:t:{tenant.TenantId:N}";
    }
}
