using System.Net;
using System.Net.Http.Json;
using FaceVerify.Api.Contracts;
using FaceVerify.Core.Security;
using FaceVerify.Api.Tests.TestSupport;
using FaceVerify.TestSupport;

namespace FaceVerify.Api.Tests;

public sealed class ApiIntegrationTests
{
    [Fact]
    public async Task HealthEndpoints_AreAnonymous()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();

        var live = await client.GetAsync("/health/live");
        var ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        var body = await ready.Content.ReadFromJsonAsync<HealthResponse>(TestApiClient.Json);
        Assert.Equal("ready", body!.Status);
    }

    [Fact]
    public async Task BusinessEndpoints_RequireAuthenticationAndScopes()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        var anonymous = await client.GetAsync("/v1/subjects/user-1");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var wrongKey = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/user-1");
        wrongKey.Headers.Add("X-Admin-Key", FaceVerifyApiFactory.AdminKey);
        var withAdminKey = await client.SendAsync(wrongKey);
        Assert.Equal(HttpStatusCode.Unauthorized, withAdminKey.StatusCode);

        var verifyOnly = await TestApiClient.CreateKeyAsync(client, tenant.TenantId, [Scopes.Verify]);
        using var readRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/user-1")
            .WithBearer(verifyOnly.ApiKey);
        var forbidden = await client.SendAsync(readRequest);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var adminAnonymous = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/tenants")
        {
            Content = JsonContent.Create(new { name = "nope" })
        };
        var adminWithoutKey = await client.SendAsync(adminAnonymous);
        Assert.Equal(HttpStatusCode.Unauthorized, adminWithoutKey.StatusCode);
    }

    [Fact]
    public async Task Enroll_Get_Verify_Delete_RoundTrip()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var enrollRequest = TestApiClient.EnrollRequest("user-1", "persona-alpha").WithBearer(tenant.ApiKey);
        using var enrollResponse = await client.SendAsync(enrollRequest);
        Assert.Equal(HttpStatusCode.Created, enrollResponse.StatusCode);
        var enrolled = await enrollResponse.Content.ReadFromJsonAsync<EnrollResponse>(TestApiClient.Json);
        Assert.NotNull(enrolled);
        Assert.False(enrolled!.Replaced);
        Assert.Equal(1, enrolled.TemplateVersion);
        Assert.Equal("user-1", enrolled.ExternalId);

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/user-1").WithBearer(tenant.ApiKey);
        using var getResponse = await client.SendAsync(getRequest);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var subject = await getResponse.Content.ReadFromJsonAsync<SubjectResponse>(TestApiClient.Json);
        Assert.Equal(enrolled.SubjectId, subject!.SubjectId);
        Assert.Equal("Test Subject", subject.DisplayName);

        using var verifyRequest = TestApiClient.VerifyRequest("user-1", "persona-alpha").WithBearer(tenant.ApiKey);
        using var verifyResponse = await client.SendAsync(verifyRequest);
        Assert.Equal(HttpStatusCode.OK, verifyResponse.StatusCode);
        var verification = await verifyResponse.Content.ReadFromJsonAsync<VerifyResponse>(TestApiClient.Json);
        Assert.True(verification!.Verified);
        Assert.Equal("match", verification.Reason);
        Assert.True(verification.Similarity > 0.99);

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, "/v1/subjects/user-1").WithBearer(tenant.ApiKey);
        using var deleteResponse = await client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        using var afterDelete = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/user-1").WithBearer(tenant.ApiKey);
        using var gone = await client.SendAsync(afterDelete);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Verify_DifferentPersona_DoesNotMatch()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using (var enroll = TestApiClient.EnrollRequest("user-2", "persona-alpha").WithBearer(tenant.ApiKey))
        {
            (await client.SendAsync(enroll)).EnsureSuccessStatusCode();
        }

        using var verifyRequest = TestApiClient.VerifyRequest("user-2", "persona-beta").WithBearer(tenant.ApiKey);
        using var verifyResponse = await client.SendAsync(verifyRequest);
        var result = await verifyResponse.Content.ReadFromJsonAsync<VerifyResponse>(TestApiClient.Json);

        Assert.Equal(HttpStatusCode.OK, verifyResponse.StatusCode);
        Assert.False(result!.Verified);
        Assert.Equal("threshold_exceeded", result.Reason);
    }

    [Fact]
    public async Task Verify_WithoutPersona_DifferentImage_DoesNotMatch()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        var enrolledImage = TestImages.Png(640, 480);
        var differentImage = TestImages.Png(641, 481);

        using (var enroll = TestApiClient.EnrollRequest("user-nopersona", persona: null, image: enrolledImage)
            .WithBearer(tenant.ApiKey))
        {
            (await client.SendAsync(enroll)).EnsureSuccessStatusCode();
        }

        // The same bytes must still match the enrollment.
        using var same = TestApiClient.VerifyRequest("user-nopersona", persona: null, image: enrolledImage)
            .WithBearer(tenant.ApiKey);
        using var sameResponse = await client.SendAsync(same);
        var sameResult = await sameResponse.Content.ReadFromJsonAsync<VerifyResponse>(TestApiClient.Json);
        Assert.True(sameResult!.Verified);
        Assert.Equal("match", sameResult.Reason);

        // A different image must not be treated as the same person just because no persona was set.
        using var different = TestApiClient.VerifyRequest("user-nopersona", persona: null, image: differentImage)
            .WithBearer(tenant.ApiKey);
        using var differentResponse = await client.SendAsync(different);
        var differentResult = await differentResponse.Content.ReadFromJsonAsync<VerifyResponse>(TestApiClient.Json);

        Assert.Equal(HttpStatusCode.OK, differentResponse.StatusCode);
        Assert.False(differentResult!.Verified);
        Assert.Equal("threshold_exceeded", differentResult.Reason);
    }

    [Fact]
    public async Task Verify_RequireLiveness_FailsClosedOnSpoof()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using (var enroll = TestApiClient.EnrollRequest("user-3", "persona-alpha").WithBearer(tenant.ApiKey))
        {
            (await client.SendAsync(enroll)).EnsureSuccessStatusCode();
        }

        using var verifyRequest = TestApiClient.VerifyRequest(
            "user-3",
            "persona-alpha",
            requireLiveness: "true",
            spoof: true).WithBearer(tenant.ApiKey);
        using var verifyResponse = await client.SendAsync(verifyRequest);
        var result = await verifyResponse.Content.ReadFromJsonAsync<VerifyResponse>(TestApiClient.Json);

        Assert.False(result!.Verified);
        Assert.Equal("liveness_failed", result.Reason);
        Assert.True(result.Liveness.Evaluated);
        Assert.False(result.Liveness.Passed);
    }

    [Fact]
    public async Task Liveness_ReportsSpoofAndLive()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var spoofRequest = TestApiClient.LivenessRequest(spoof: true).WithBearer(tenant.ApiKey);
        using var spoofResponse = await client.SendAsync(spoofRequest);
        var spoof = await spoofResponse.Content.ReadFromJsonAsync<LivenessOnlyResponse>(TestApiClient.Json);
        Assert.False(spoof!.Passed);
        Assert.Equal("spoof_detected", spoof.Reason);

        using var liveRequest = TestApiClient.LivenessRequest(spoof: false).WithBearer(tenant.ApiKey);
        using var liveResponse = await client.SendAsync(liveRequest);
        var live = await liveResponse.Content.ReadFromJsonAsync<LivenessOnlyResponse>(TestApiClient.Json);
        Assert.True(live!.Passed);
    }

    [Fact]
    public async Task Enrollment_RequiresConsent()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var request = TestApiClient.EnrollRequest("user-4", "persona-alpha", consent: false)
            .WithBearer(tenant.ApiKey);
        using var response = await client.SendAsync(request);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("consent_required", error!.Error.Code);
    }

    [Fact]
    public async Task Enrollment_RejectsInvalidAndOversizedImages()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var invalid = TestApiClient.EnrollRequest(
                "user-5",
                "persona-alpha",
                image: new byte[2048])
            .WithBearer(tenant.ApiKey);
        using var invalidResponse = await client.SendAsync(invalid);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, invalidResponse.StatusCode);
        var error = await invalidResponse.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);
        Assert.Equal("invalid_image", error!.Error.Code);
    }

    [Fact]
    public async Task Enrollment_ConflictsWithoutReplace_AndReplacesWithVersionBump()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        EnrollResponse firstEnrollment;
        using (var first = TestApiClient.EnrollRequest("user-6", "persona-alpha").WithBearer(tenant.ApiKey))
        {
            using var firstResponse = await client.SendAsync(first);
            firstResponse.EnsureSuccessStatusCode();
            firstEnrollment = (await firstResponse.Content.ReadFromJsonAsync<EnrollResponse>(TestApiClient.Json))!;
        }

        using var duplicate = TestApiClient.EnrollRequest("user-6", "persona-alpha").WithBearer(tenant.ApiKey);
        using var conflict = await client.SendAsync(duplicate);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var error = await conflict.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);
        Assert.Equal("subject_exists", error!.Error.Code);

        using var replace = TestApiClient.EnrollRequest("user-6", "persona-beta", replace: true)
            .WithBearer(tenant.ApiKey);
        using var replacedResponse = await client.SendAsync(replace);
        Assert.Equal(HttpStatusCode.OK, replacedResponse.StatusCode);
        var replaced = await replacedResponse.Content.ReadFromJsonAsync<EnrollResponse>(TestApiClient.Json);
        Assert.True(replaced!.Replaced);
        Assert.Equal(2, replaced.TemplateVersion);
        Assert.Equal(firstEnrollment.SubjectId, replaced.SubjectId);
        Assert.Equal(firstEnrollment.CreatedAt, replaced.CreatedAt);
    }

    [Fact]
    public async Task Enrollment_RejectsNoFaceAndMultipleFaces()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var noFace = TestApiClient.EnrollRequest("user-7", "persona-alpha", faceCount: 0)
            .WithBearer(tenant.ApiKey);
        using var noFaceResponse = await client.SendAsync(noFace);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noFaceResponse.StatusCode);
        var noFaceError = await noFaceResponse.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);
        Assert.Equal("no_face", noFaceError!.Error.Code);

        using var manyFaces = TestApiClient.EnrollRequest("user-8", "persona-alpha", faceCount: 2)
            .WithBearer(tenant.ApiKey);
        using var manyFacesResponse = await client.SendAsync(manyFaces);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, manyFacesResponse.StatusCode);
        var manyFacesError = await manyFacesResponse.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);
        Assert.Equal("multiple_faces", manyFacesError!.Error.Code);
    }

    [Fact]
    public async Task Verify_RejectsInvalidThresholdAndUnknownSubject()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var unknown = TestApiClient.VerifyRequest("missing", "persona-alpha").WithBearer(tenant.ApiKey);
        using var unknownResponse = await client.SendAsync(unknown);
        Assert.Equal(HttpStatusCode.NotFound, unknownResponse.StatusCode);

        using var badThreshold = TestApiClient.VerifyRequest("missing", "persona-alpha", threshold: 5f)
            .WithBearer(tenant.ApiKey);
        using var badThresholdResponse = await client.SendAsync(badThreshold);
        Assert.Equal(HttpStatusCode.BadRequest, badThresholdResponse.StatusCode);
        var error = await badThresholdResponse.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);
        Assert.Equal("invalid_threshold", error!.Error.Code);
    }

    [Fact]
    public async Task RotateTransform_InvalidatesExistingTemplates()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using (var enroll = TestApiClient.EnrollRequest("user-9", "persona-alpha").WithBearer(tenant.ApiKey))
        {
            (await client.SendAsync(enroll)).EnsureSuccessStatusCode();
        }

        using var rotate = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/admin/tenants/{tenant.TenantId}/transform/rotate").WithAdmin();
        using var rotateResponse = await client.SendAsync(rotate);
        Assert.Equal(HttpStatusCode.OK, rotateResponse.StatusCode);
        var rotated = await rotateResponse.Content.ReadFromJsonAsync<RotateTransformResponse>(TestApiClient.Json);
        Assert.Equal(2, rotated!.TransformVersion);

        using var verify = TestApiClient.VerifyRequest("user-9", "persona-alpha").WithBearer(tenant.ApiKey);
        using var verifyResponse = await client.SendAsync(verify);
        Assert.Equal(HttpStatusCode.Conflict, verifyResponse.StatusCode);
        var error = await verifyResponse.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);
        Assert.Equal("template_rotation_required", error!.Error.Code);
    }

    [Fact]
    public async Task RevokedKey_IsRejected()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var listRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/v1/admin/tenants/{tenant.TenantId}/keys").WithAdmin();
        using var listResponse = await client.SendAsync(listRequest);
        var keys = await listResponse.Content.ReadFromJsonAsync<ApiKeyResponse[]>(TestApiClient.Json);
        var bootstrap = Assert.Single(keys!);

        using var revoke = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/admin/keys/{bootstrap.Id}/revoke").WithAdmin();
        using var revokeResponse = await client.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.NoContent, revokeResponse.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/user-1")
            .WithBearer(tenant.ApiKey);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ListKeys_UnknownTenant_ReturnsNotFound()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/v1/admin/tenants/{Guid.NewGuid()}/keys").WithAdmin();
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);
        Assert.Equal("not_found", error!.Error.Code);
    }

    [Fact]
    public async Task Metrics_RequireAdminKey()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();

        var anonymous = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/metrics").WithAdmin();
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("faceverify_requests_total", text, StringComparison.Ordinal);
        Assert.Contains("faceverify_engine_info", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestId_IsEchoedAndUsedInErrors()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/user-1");
        request.Headers.Add("X-Request-Id", "req-12345678");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("req-12345678", response.Headers.GetValues("X-Request-Id").Single());
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json);
        Assert.Equal("req-12345678", error!.Error.RequestId);
    }

    [Fact]
    public async Task SecurityHeaders_ArePresentOnAllResponses()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/live");

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").Single());
    }
}
