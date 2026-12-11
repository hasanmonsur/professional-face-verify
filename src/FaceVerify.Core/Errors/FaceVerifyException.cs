namespace FaceVerify.Core.Errors;

public static class ErrorCodes
{
    public const string InvalidRequest = "invalid_request";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string SubjectExists = "subject_exists";
    public const string InvalidImage = "invalid_image";
    public const string ImageTooLarge = "image_too_large";
    public const string InvalidThreshold = "invalid_threshold";
    public const string ConsentRequired = "consent_required";
    public const string NoFace = "no_face";
    public const string MultipleFaces = "multiple_faces";
    public const string LowQuality = "low_quality";
    public const string LivenessFailed = "liveness_failed";
    public const string LivenessUnavailable = "liveness_unavailable";
    public const string TemplateRotationRequired = "template_rotation_required";
    public const string TemplateEngineMismatch = "template_engine_mismatch";
    public const string TemplateUnreadable = "template_unreadable";
    public const string EngineUnavailable = "engine_unavailable";
    public const string RateLimited = "rate_limited";
    public const string InternalError = "internal_error";
}

public sealed class FaceVerifyException : Exception
{
    public FaceVerifyException(string code, string message, int statusCode = 400, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        StatusCode = statusCode;
    }

    public string Code { get; }
    public int StatusCode { get; }

    public static FaceVerifyException Invalid(string code, string message) => new(code, message, 400);
    public static FaceVerifyException Unprocessable(string code, string message) => new(code, message, 422);
    public static FaceVerifyException NotFound(string code = ErrorCodes.NotFound) => new(code, "The requested resource was not found.", 404);
    public static FaceVerifyException Forbidden(string message = "The caller is not allowed to perform this operation.") => new(ErrorCodes.Forbidden, message, 403);
    public static FaceVerifyException Conflict(string code, string message) => new(code, message, 409);
    public static FaceVerifyException TooLarge(string message) => new(ErrorCodes.ImageTooLarge, message, 413);
    public static FaceVerifyException Unavailable(string code, string message) => new(code, message, 503);
    public static FaceVerifyException Internal(string code, string message, Exception? inner = null) => new(code, message, 500, inner);
}
