using Microsoft.Extensions.Logging;

namespace FaceVerify.Api.Http;

/// <summary>Source-generated, allocation-light log messages for the request pipeline.</summary>
internal static partial class ApiLog
{
    [LoggerMessage(
        EventId = 1000,
        Level = LogLevel.Error,
        Message = "Request {RequestId} failed with {Code}.")]
    public static partial void RequestFailed(ILogger logger, Exception exception, string requestId, string code);

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Information,
        Message = "Request {RequestId} rejected with {Code} ({Status}).")]
    public static partial void RequestRejected(ILogger logger, string requestId, string code, int status);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Information,
        Message = "Request {RequestId} had an invalid payload ({Status}).")]
    public static partial void InvalidPayload(ILogger logger, string requestId, int status);

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Error,
        Message = "Unhandled exception for request {RequestId}.")]
    public static partial void Unhandled(ILogger logger, Exception exception, string requestId);
}
