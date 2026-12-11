using System.Text.Json;
using FaceVerify.Api.Contracts;
using FaceVerify.Core.Errors;

namespace FaceVerify.Api.Http;

/// <summary>
/// Maps domain exceptions to the stable JSON error envelope and prevents internal
/// exception details from leaking to callers.
/// </summary>
public sealed class ApiExceptionMiddleware(RequestDelegate next, ILogger<ApiExceptionMiddleware> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (FaceVerifyException ex)
        {
            if (ex.StatusCode >= 500)
            {
                ApiLog.RequestFailed(logger, ex, context.GetRequestId(), ex.Code);
            }
            else
            {
                ApiLog.RequestRejected(logger, context.GetRequestId(), ex.Code, ex.StatusCode);
            }

            await WriteErrorAsync(context, ex.StatusCode, ex.Code, ex.Message).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex)
        {
            ApiLog.InvalidPayload(logger, context.GetRequestId(), ex.StatusCode);

            var status = ex.StatusCode is >= 400 and <= 599
                ? ex.StatusCode
                : StatusCodes.Status400BadRequest;

            if (status == StatusCodes.Status413PayloadTooLarge)
            {
                await WriteErrorAsync(
                    context,
                    status,
                    ErrorCodes.ImageTooLarge,
                    "The uploaded image exceeds the allowed size.").ConfigureAwait(false);
                return;
            }

            await WriteErrorAsync(
                context,
                status,
                ErrorCodes.InvalidRequest,
                "The request body is malformed or too large.").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client disconnected or the request timeout elapsed. There is no one to answer.
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 499;
            }
        }
        catch (Exception ex)
        {
            ApiLog.Unhandled(logger, ex, context.GetRequestId());
            await WriteErrorAsync(
                context,
                StatusCodes.Status500InternalServerError,
                ErrorCodes.InternalError,
                "An unexpected error occurred.").ConfigureAwait(false);
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, int status, string code, string message)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        if (status == StatusCodes.Status401Unauthorized &&
            !context.Response.Headers.ContainsKey("WWW-Authenticate"))
        {
            context.Response.Headers.WWWAuthenticate = "Bearer realm=\"faceverify\"";
        }

        var body = JsonSerializer.Serialize(
            new ErrorResponse(new ErrorBody(code, message, context.GetRequestId())),
            JsonOptions);

        await context.Response.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }
}
