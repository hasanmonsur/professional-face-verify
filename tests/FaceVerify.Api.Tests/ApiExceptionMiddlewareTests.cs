using System.Text.Json;
using FaceVerify.Api.Contracts;
using FaceVerify.Api.Http;
using FaceVerify.Core.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace FaceVerify.Api.Tests;

public sealed class ApiExceptionMiddlewareTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task OversizedBody_MapsTo413ImageTooLarge()
    {
        var context = NewContext();
        var middleware = new ApiExceptionMiddleware(
            _ => throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge),
            NullLogger<ApiExceptionMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        context.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<ErrorResponse>(
            context.Response.Body,
            JsonOptions);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, context.Response.StatusCode);
        Assert.Equal(ErrorCodes.ImageTooLarge, body!.Error.Code);
    }

    [Fact]
    public async Task MalformedBody_MapsTo400InvalidRequest()
    {
        var context = NewContext();
        var middleware = new ApiExceptionMiddleware(
            _ => throw new BadHttpRequestException("Malformed body.", StatusCodes.Status400BadRequest),
            NullLogger<ApiExceptionMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        context.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<ErrorResponse>(
            context.Response.Body,
            JsonOptions);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal(ErrorCodes.InvalidRequest, body!.Error.Code);
    }

    private static DefaultHttpContext NewContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Response.Body = new MemoryStream();
        return context;
    }
}
