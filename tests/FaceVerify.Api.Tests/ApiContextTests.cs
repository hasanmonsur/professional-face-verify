using System.Net;
using FaceVerify.Api.Http;
using Microsoft.AspNetCore.Http;

namespace FaceVerify.Api.Tests;

public sealed class ApiContextTests
{
    [Fact]
    public void InitializeRequestContext_EchoesValidRequestId()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Request-Id"] = "req-12345678";

        context.InitializeRequestContext();

        Assert.Equal("req-12345678", context.GetRequestId());
        Assert.Equal("req-12345678", context.Response.Headers["X-Request-Id"].ToString());
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has space 123")]
    [InlineData("bad$characters")]
    [InlineData("012345678901234567890123456789012345678901234567890123456789012345")]
    public void InitializeRequestContext_ReplacesInvalidRequestId(string incoming)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Request-Id"] = incoming;

        context.InitializeRequestContext();

        var requestId = context.GetRequestId();
        Assert.NotEqual(incoming, requestId);
        Assert.Equal(32, requestId.Length);
        Assert.All(requestId, static c => Assert.True(Uri.IsHexDigit(c)));
        Assert.Equal(requestId, context.Response.Headers["X-Request-Id"].ToString());
    }

    [Fact]
    public void SecurityHeaders_AreSetAndHstsOnlyOnHttps()
    {
        var context = new DefaultHttpContext();
        context.AddSecurityHeaders(isHttps: false);

        Assert.Equal("nosniff", context.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("DENY", context.Response.Headers["X-Frame-Options"].ToString());
        Assert.Equal("no-referrer", context.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("no-store", context.Response.Headers["Cache-Control"].ToString());
        Assert.False(context.Response.Headers.ContainsKey("Strict-Transport-Security"));

        context.AddSecurityHeaders(isHttps: true);

        Assert.Equal(
            "max-age=31536000; includeSubDomains",
            context.Response.Headers["Strict-Transport-Security"].ToString());
    }

    [Fact]
    public void UserAgent_IsBoundedAndBlankIsDropped()
    {
        var context = new DefaultHttpContext();
        Assert.Null(context.GetUserAgent());

        context.Request.Headers.UserAgent = "unit-test-agent";
        Assert.Equal("unit-test-agent", context.GetUserAgent());

        context.Request.Headers.UserAgent = new string('a', 300);
        Assert.Equal(256, context.GetUserAgent()!.Length);
    }

    [Fact]
    public void ClientIp_ComesFromConnection()
    {
        var context = new DefaultHttpContext();
        Assert.Null(context.GetClientIp());

        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.Equal("127.0.0.1", context.GetClientIp());
    }

    [Fact]
    public void HashForMetrics_IsStableAndOpaque()
    {
        var first = ApiContext.HashForMetrics("tenant-1");
        var second = ApiContext.HashForMetrics("tenant-1");
        var other = ApiContext.HashForMetrics("tenant-2");

        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
        Assert.Equal(16, first.Length);
        Assert.All(first, static c => Assert.True(Uri.IsHexDigit(c)));
    }
}
