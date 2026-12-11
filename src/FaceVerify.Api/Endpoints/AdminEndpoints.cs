using FaceVerify.Api.Contracts;
using FaceVerify.Api.Http;
using FaceVerify.Core.Models;
using FaceVerify.Core.Services;

namespace FaceVerify.Api.Endpoints;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/admin")
            .WithTags("Admin")
            .WithMetadata(new AdminRequirement())
            .WithMetadata(new RateLimitRequirement(LimitClass.Admin));

        group.MapPost("/tenants", CreateTenantAsync)
            .WithName("CreateTenant")
            .WithSummary("Create a tenant and its first API key. The key is returned once only.")
            .Produces<CreateTenantResponse>(StatusCodes.Status201Created)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status401Unauthorized);

        group.MapPost("/tenants/{tenantId:guid}/keys", CreateKeyAsync)
            .WithName("CreateApiKey")
            .WithSummary("Issue a scoped API key for a tenant.")
            .Produces<CreateApiKeyResponse>(StatusCodes.Status201Created)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapGet("/tenants/{tenantId:guid}/keys", ListKeysAsync)
            .WithName("ListApiKeys")
            .WithSummary("List API keys for a tenant without exposing their secrets.")
            .Produces<ApiKeyResponse[]>(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPost("/keys/{keyId:guid}/revoke", RevokeKeyAsync)
            .WithName("RevokeApiKey")
            .WithSummary("Revoke an API key immediately.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPost("/tenants/{tenantId:guid}/transform/rotate", RotateTransformAsync)
            .WithName("RotateTransformKey")
            .WithSummary("Rotate the tenant's cancellable-biometrics key and require re-enrollment.")
            .Produces<RotateTransformResponse>(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPost("/kek/rewrap", RewrapAsync)
            .WithName("RewrapTenantKeys")
            .WithSummary("Re-wrap every tenant key with the current key-encryption key.")
            .Produces<RewrapResponse>(StatusCodes.Status200OK);

        return app;
    }

    private static async Task<IResult> CreateTenantAsync(
        CreateTenantBody body,
        HttpContext context,
        AdminService service,
        CancellationToken cancellationToken)
    {
        var result = await service.CreateTenantAsync(
            new CreateTenantRequest(body.Name),
            context.GetRequestId(),
            context.GetClientIp(),
            cancellationToken).ConfigureAwait(false);

        return Results.Created(
            $"/v1/admin/tenants/{result.TenantId}",
            new CreateTenantResponse(
                result.TenantId,
                result.ApiKey,
                result.KeyPrefix,
                result.Scopes,
                result.CreatedAt));
    }

    private static async Task<IResult> CreateKeyAsync(
        Guid tenantId,
        CreateApiKeyBody body,
        HttpContext context,
        AdminService service,
        CancellationToken cancellationToken)
    {
        var result = await service.CreateApiKeyAsync(
            tenantId,
            new CreateApiKeyRequest(body.Name, body.Scopes ?? [], body.ExpiresAt),
            context.GetRequestId(),
            context.GetClientIp(),
            cancellationToken).ConfigureAwait(false);

        return Results.Created(
            $"/v1/admin/tenants/{result.TenantId}/keys/{result.KeyId}",
            new CreateApiKeyResponse(
                result.KeyId,
                result.TenantId,
                result.ApiKey,
                result.KeyPrefix,
                result.Scopes,
                result.ExpiresAt));
    }

    private static async Task<IResult> ListKeysAsync(
        Guid tenantId,
        AdminService service,
        CancellationToken cancellationToken)
    {
        var keys = await service.ListApiKeysAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var body = keys.Select(static key => new ApiKeyResponse(
            key.Id,
            key.Name,
            key.KeyPrefix,
            key.Scopes,
            key.CreatedAt,
            key.ExpiresAt,
            key.RevokedAt,
            key.LastUsedAt)).ToArray();

        return Results.Ok(body);
    }

    private static async Task<IResult> RevokeKeyAsync(
        Guid keyId,
        HttpContext context,
        AdminService service,
        CancellationToken cancellationToken)
    {
        await service.RevokeApiKeyAsync(
            keyId,
            context.GetRequestId(),
            context.GetClientIp(),
            cancellationToken).ConfigureAwait(false);

        return Results.NoContent();
    }

    private static async Task<IResult> RotateTransformAsync(
        Guid tenantId,
        HttpContext context,
        AdminService service,
        CancellationToken cancellationToken)
    {
        var result = await service.RotateTransformAsync(
            tenantId,
            context.GetRequestId(),
            context.GetClientIp(),
            cancellationToken).ConfigureAwait(false);

        return Results.Ok(new RotateTransformResponse(result.TenantId, result.TransformVersion, true));
    }

    private static async Task<IResult> RewrapAsync(
        HttpContext context,
        AdminService service,
        CancellationToken cancellationToken)
    {
        var result = await service.RewrapTenantKeysAsync(
            context.GetRequestId(),
            context.GetClientIp(),
            cancellationToken).ConfigureAwait(false);

        return Results.Ok(new RewrapResponse(result.TenantsRewrapped, result.Failures));
    }
}
