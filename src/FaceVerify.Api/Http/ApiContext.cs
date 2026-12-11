using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FaceVerify.Core.Models;
using FaceVerify.Core.Security;

namespace FaceVerify.Api.Http;

public static partial class ApiContext
{
    public const string TenantItem = "faceverify.tenant";
    public const string AdminItem = "faceverify.admin";
    public const string RequestIdItem = "faceverify.request_id";
    public const string ClientIpItem = "faceverify.client_ip";
    public const string UserAgentItem = "faceverify.user_agent";

    [GeneratedRegex("^[A-Za-z0-9._:-]{8,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex RequestIdPattern();

    public static TenantContext GetTenant(this HttpContext context) =>
        context.Items[TenantItem] as TenantContext
        ?? throw new InvalidOperationException("Tenant context is missing.");

    public static string GetRequestId(this HttpContext context) =>
        context.Items[RequestIdItem] as string ?? context.TraceIdentifier;

    public static string? GetClientIp(this HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString();

    public static string? GetUserAgent(this HttpContext context)
    {
        var value = context.Request.Headers.UserAgent.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= 256 ? value : value[..256];
    }

    public static void InitializeRequestContext(this HttpContext context)
    {
        var incoming = context.Request.Headers["X-Request-Id"].ToString();
        var requestId = RequestIdPattern().IsMatch(incoming) ? incoming : Guid.NewGuid().ToString("N");
        context.Items[RequestIdItem] = requestId;
        context.Response.Headers["X-Request-Id"] = requestId;

        var ip = context.GetClientIp();
        if (ip is not null)
        {
            context.Items[ClientIpItem] = ip;
        }

        var userAgent = context.GetUserAgent();
        if (userAgent is not null)
        {
            context.Items[UserAgentItem] = userAgent;
        }
    }

    public static void AddSecurityHeaders(this HttpContext context, bool isHttps)
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        headers["Cache-Control"] = "no-store";
        headers["Pragma"] = "no-cache";
        if (isHttps)
        {
            headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        }
    }

    public static string HashForMetrics(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    public static long ElapsedMicroseconds(long startedTimestamp) =>
        (long)(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds * 1000);
}
