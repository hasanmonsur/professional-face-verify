using FaceVerify.Api.Http;
using FaceVerify.Core.Options;
using FaceVerify.Core.Security;

namespace FaceVerify.Api.Endpoints;

public static class SubjectEndpoints
{
    public static IEndpointRouteBuilder MapSubjectEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/subjects")
            .WithTags("Subjects");

        group.MapPost("/", EnrollAsync)
            .WithName("EnrollSubject")
            .WithSummary("Register or re-enroll a subject from one or more face images.")
            .WithMetadata(new ScopeRequirement(Scopes.SubjectsWrite))
            .WithMetadata(new RateLimitRequirement(LimitClass.Enroll))
            .Produces<Contracts.EnrollResponse>(StatusCodes.Status201Created)
            .Produces<Contracts.EnrollResponse>(StatusCodes.Status200OK)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status413PayloadTooLarge)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status415UnsupportedMediaType)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status429TooManyRequests);

        group.MapGet("/{**externalId}", GetAsync)
            .WithName("GetSubject")
            .WithSummary("Read non-biometric metadata for a registered subject.")
            .WithMetadata(new ScopeRequirement(Scopes.SubjectsRead))
            .Produces<Contracts.SubjectResponse>(StatusCodes.Status200OK)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapDelete("/{**externalId}", DeleteAsync)
            .WithName("DeleteSubject")
            .WithSummary("Irreversibly delete a subject and its biometric template.")
            .WithMetadata(new ScopeRequirement(Scopes.SubjectsWrite))
            .Produces(StatusCodes.Status204NoContent)
            .Produces<Contracts.ErrorResponse>(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> EnrollAsync(
        HttpContext context,
        Core.Services.EnrollmentService service,
        FaceVerificationOptions face,
        ImageOptions imageOptions,
        IHostEnvironment environment,
        Metrics.FaceVerifyMetrics metrics,
        CancellationToken cancellationToken)
    {
        var dev = DevFlags.Read(context, environment);
        await using var multipart = await MultipartReader.ReadAsync(
            context.Request,
            "image",
            face.Enrollment.MinImages,
            face.Enrollment.MaxImages,
            imageOptions,
            cancellationToken).ConfigureAwait(false);

        var externalId = MultipartReader.RequiredString(
            multipart.Form,
            "externalId",
            InputRules.MaxExternalIdLength) ?? string.Empty;

        var images = multipart.Images
            .Select(image => new Core.Models.ImagePayload(
                image.Bytes,
                image.ContentType,
                dev.Persona,
                dev.Liveness,
                dev.FaceCount))
            .ToArray();

        var request = new Core.Models.EnrollmentRequest(
            externalId,
            MultipartReader.OptionalString(multipart.Form, "displayName", InputRules.MaxDisplayNameLength),
            MultipartReader.Bool(multipart.Form, "consent", false),
            MultipartReader.RequiredString(multipart.Form, "consentVersion", InputRules.MaxConsentVersionLength) ?? string.Empty,
            MultipartReader.Bool(multipart.Form, "replace", false),
            images,
            context.GetRequestId(),
            context.GetClientIp(),
            context.GetUserAgent());

        var result = await service.EnrollAsync(context.GetTenant(), request, cancellationToken).ConfigureAwait(false);
        metrics.RecordOutcome(result.Replaced ? "enroll_replaced" : "enroll_created");

        var body = new Contracts.EnrollResponse(
            result.SubjectId,
            result.ExternalId,
            result.DisplayName,
            result.ImagesAccepted,
            result.Quality,
            result.TemplateVersion,
            result.EngineId,
            result.CreatedAt,
            result.UpdatedAt,
            result.Replaced);

        return result.Replaced
            ? Results.Ok(body)
            : Results.Created($"/v1/subjects/{Uri.EscapeDataString(result.ExternalId)}", body);
    }

    private static async Task<IResult> GetAsync(
        string externalId,
        HttpContext context,
        Core.Services.SubjectService service,
        CancellationToken cancellationToken)
    {
        var subject = await service.GetAsync(context.GetTenant(), externalId, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new Contracts.SubjectResponse(
            subject.Id,
            subject.ExternalId,
            subject.DisplayName,
            subject.EngineId,
            subject.TemplateVersion,
            subject.ImagesCount,
            subject.Quality,
            subject.ConsentAt,
            subject.ConsentVersion,
            subject.CreatedAt,
            subject.UpdatedAt));
    }

    private static async Task<IResult> DeleteAsync(
        string externalId,
        HttpContext context,
        Core.Services.SubjectService service,
        Metrics.FaceVerifyMetrics metrics,
        CancellationToken cancellationToken)
    {
        var deleted = await service.DeleteAsync(
            context.GetTenant(),
            externalId,
            context.GetRequestId(),
            context.GetClientIp(),
            context.GetUserAgent(),
            cancellationToken).ConfigureAwait(false);

        if (!deleted)
        {
            throw Core.Errors.FaceVerifyException.NotFound();
        }

        metrics.RecordOutcome("subject_deleted");
        return Results.NoContent();
    }
}
