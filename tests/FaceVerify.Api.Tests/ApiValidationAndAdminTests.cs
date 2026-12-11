using System.Net;
using System.Net.Http.Json;
using FaceVerify.Api.Contracts;
using FaceVerify.Core.Security;
using FaceVerify.Api.Tests.TestSupport;
using FaceVerify.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace FaceVerify.Api.Tests;

public sealed class ApiValidationAndAdminTests
{
    [Fact]
    public async Task Enroll_MultipleImagesWithSamePersona_AcceptsAllImages()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        byte[][] images =
        [
            TestImages.Png(640, 480),
            TestImages.Png(641, 480),
            TestImages.Png(642, 480)
        ];
        using var request = TestApiClient.EnrollRequestWithImages("multi-ok", images, "persona-alpha")
            .WithBearer(tenant.ApiKey);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<EnrollResponse>(TestApiClient.Json);
        Assert.Equal(3, body!.ImagesAccepted);
        Assert.Equal(1, body.TemplateVersion);
    }

    [Fact]
    public async Task Enroll_DifferentPeople_ReturnsLowQuality()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        byte[][] images =
        [
            TestImages.Png(640, 480),
            TestImages.Png(641, 481)
        ];
        using var request = TestApiClient.EnrollRequestWithImages("multi-mismatch", images)
            .WithBearer(tenant.ApiKey);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("low_quality", (await ReadErrorAsync(response)).Error.Code);
    }

    [Fact]
    public async Task Enroll_TruncatesLongDisplayNameAndPersistsConsent()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var request = TestApiClient.EnrollRequest(
                "long-name",
                "persona-alpha",
                displayName: new string('x', 300))
            .WithBearer(tenant.ApiKey);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var enrolled = await response.Content.ReadFromJsonAsync<EnrollResponse>(TestApiClient.Json);
        Assert.Equal(256, enrolled!.DisplayName!.Length);

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/long-name")
            .WithBearer(tenant.ApiKey);
        using var getResponse = await client.SendAsync(getRequest);
        var subject = await getResponse.Content.ReadFromJsonAsync<SubjectResponse>(TestApiClient.Json);
        Assert.Equal(256, subject!.DisplayName!.Length);
        Assert.Equal("v1", subject.ConsentVersion);
        Assert.Equal(1, subject.ImagesCount);
    }

    [Fact]
    public async Task Enroll_RejectsInvalidExternalIdAndConsentVersion()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var badId = TestApiClient.EnrollRequest("-leading", "persona-alpha").WithBearer(tenant.ApiKey);
        using var badIdResponse = await client.SendAsync(badId);
        Assert.Equal(HttpStatusCode.BadRequest, badIdResponse.StatusCode);
        Assert.Equal("invalid_request", (await ReadErrorAsync(badIdResponse)).Error.Code);

        using var badConsent = TestApiClient.EnrollRequest(
                "user-bad-consent",
                "persona-alpha",
                consentVersion: "   ")
            .WithBearer(tenant.ApiKey);
        using var badConsentResponse = await client.SendAsync(badConsent);
        Assert.Equal(HttpStatusCode.BadRequest, badConsentResponse.StatusCode);
        Assert.Equal("invalid_request", (await ReadErrorAsync(badConsentResponse)).Error.Code);
    }

    [Fact]
    public async Task Delete_MissingSubject_ReturnsNotFound()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Delete, "/v1/subjects/never-existed")
            .WithBearer(tenant.ApiKey);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", (await ReadErrorAsync(response)).Error.Code);
    }

    [Fact]
    public async Task ScopedKeys_EnforceEachScope()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        var writeKey = await TestApiClient.CreateKeyAsync(client, tenant.TenantId, [Scopes.SubjectsWrite]);
        using (var enroll = TestApiClient.EnrollRequest("scoped-user", "persona-alpha").WithBearer(writeKey.ApiKey))
        {
            (await client.SendAsync(enroll)).EnsureSuccessStatusCode();
        }

        using var writeRead = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/scoped-user")
            .WithBearer(writeKey.ApiKey);
        using var writeReadResponse = await client.SendAsync(writeRead);
        Assert.Equal(HttpStatusCode.Forbidden, writeReadResponse.StatusCode);
        Assert.Equal("forbidden", (await ReadErrorAsync(writeReadResponse)).Error.Code);

        var readKey = await TestApiClient.CreateKeyAsync(client, tenant.TenantId, [Scopes.SubjectsRead]);
        using var readRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/scoped-user")
            .WithBearer(readKey.ApiKey);
        using var readResponse = await client.SendAsync(readRequest);
        Assert.Equal(HttpStatusCode.OK, readResponse.StatusCode);

        using var readEnroll = TestApiClient.EnrollRequest("blocked-by-read", "persona-alpha")
            .WithBearer(readKey.ApiKey);
        using var readEnrollResponse = await client.SendAsync(readEnroll);
        Assert.Equal(HttpStatusCode.Forbidden, readEnrollResponse.StatusCode);

        var verifyKey = await TestApiClient.CreateKeyAsync(client, tenant.TenantId, [Scopes.Verify]);
        using var verify = TestApiClient.VerifyRequest("scoped-user", "persona-alpha")
            .WithBearer(verifyKey.ApiKey);
        using var verifyResponse = await client.SendAsync(verify);
        var verification = await verifyResponse.Content.ReadFromJsonAsync<VerifyResponse>(TestApiClient.Json);
        Assert.Equal(HttpStatusCode.OK, verifyResponse.StatusCode);
        Assert.True(verification!.Verified);

        using var verifyEnroll = TestApiClient.EnrollRequest("blocked-by-verify", "persona-alpha")
            .WithBearer(verifyKey.ApiKey);
        using var verifyEnrollResponse = await client.SendAsync(verifyEnroll);
        Assert.Equal(HttpStatusCode.Forbidden, verifyEnrollResponse.StatusCode);
    }

    [Fact]
    public async Task XApiKeyHeader_IsAcceptedAsBearerAlternative()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/subjects/does-not-exist");
        request.Headers.Add("X-Api-Key", tenant.ApiKey);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Admin_CreateKey_ValidatesScopesExpiryAndTenant()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var emptyScopes = CreateKeyRequest(tenant.TenantId, "k", [], null);
        using var emptyScopesResponse = await client.SendAsync(emptyScopes);
        Assert.Equal(HttpStatusCode.BadRequest, emptyScopesResponse.StatusCode);
        Assert.Equal("invalid_request", (await ReadErrorAsync(emptyScopesResponse)).Error.Code);

        using var unknownScope = CreateKeyRequest(tenant.TenantId, "k", ["admin"], null);
        using var unknownScopeResponse = await client.SendAsync(unknownScope);
        Assert.Equal(HttpStatusCode.BadRequest, unknownScopeResponse.StatusCode);

        using var expired = CreateKeyRequest(
            tenant.TenantId,
            "k",
            [Scopes.Verify],
            DateTimeOffset.UtcNow.AddMinutes(-5));
        using var expiredResponse = await client.SendAsync(expired);
        Assert.Equal(HttpStatusCode.BadRequest, expiredResponse.StatusCode);

        using var unknownTenant = CreateKeyRequest(Guid.NewGuid(), "k", [Scopes.Verify], null);
        using var unknownTenantResponse = await client.SendAsync(unknownTenant);
        Assert.Equal(HttpStatusCode.NotFound, unknownTenantResponse.StatusCode);
    }

    [Fact]
    public async Task Admin_RevokeUnknownKey_ReturnsNotFound()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/admin/keys/{Guid.NewGuid()}/revoke").WithAdmin();
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", (await ReadErrorAsync(response)).Error.Code);
    }

    [Fact]
    public async Task Admin_RotateUnknownTenant_ReturnsNotFound()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/admin/tenants/{Guid.NewGuid()}/transform/rotate").WithAdmin();
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", (await ReadErrorAsync(response)).Error.Code);
    }

    [Fact]
    public async Task Admin_Rewrap_KeepsTenantUsable()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using (var enroll = TestApiClient.EnrollRequest("rewrap-user", "persona-alpha").WithBearer(tenant.ApiKey))
        {
            (await client.SendAsync(enroll)).EnsureSuccessStatusCode();
        }

        using var rewrap = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/kek/rewrap").WithAdmin();
        using var rewrapResponse = await client.SendAsync(rewrap);
        rewrapResponse.EnsureSuccessStatusCode();
        var rewrapped = await rewrapResponse.Content.ReadFromJsonAsync<RewrapResponse>(TestApiClient.Json);
        Assert.True(rewrapped!.TenantsRewrapped >= 1);
        Assert.Equal(0, rewrapped.Failures);

        using var verify = TestApiClient.VerifyRequest("rewrap-user", "persona-alpha").WithBearer(tenant.ApiKey);
        using var verifyResponse = await client.SendAsync(verify);
        var verification = await verifyResponse.Content.ReadFromJsonAsync<VerifyResponse>(TestApiClient.Json);
        Assert.True(verification!.Verified);
    }

    [Fact]
    public async Task Verify_RequireLiveness_LivePasses()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using (var enroll = TestApiClient.EnrollRequest("live-user", "persona-alpha").WithBearer(tenant.ApiKey))
        {
            (await client.SendAsync(enroll)).EnsureSuccessStatusCode();
        }

        using var verify = TestApiClient.VerifyRequest(
                "live-user",
                "persona-alpha",
                requireLiveness: "true")
            .WithBearer(tenant.ApiKey);
        using var response = await client.SendAsync(verify);
        var result = await response.Content.ReadFromJsonAsync<VerifyResponse>(TestApiClient.Json);

        Assert.True(result!.Verified);
        Assert.True(result.Liveness.Evaluated);
        Assert.True(result.Liveness.Passed);
    }

    [Fact]
    public async Task Enroll_OversizedImage_Returns413ImageTooLarge()
    {
        using var factory = new FaceVerifyApiFactory(services => services.AddSingleton(
            new FaceVerify.Core.Options.ImageOptions { MinBytes = 1024, MaxBytes = 2048 }));
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using var request = TestApiClient.EnrollRequest(
                "oversized",
                "persona-alpha",
                image: TestImages.Png(640, 480, totalBytes: 4096))
            .WithBearer(tenant.ApiKey);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("image_too_large", (await ReadErrorAsync(response)).Error.Code);
    }

    [Fact]
    public async Task Verify_ExceedingRateLimit_Returns429WithRetryAfter()
    {
        using var factory = new FaceVerifyApiFactory(services => services.AddSingleton(
            new FaceVerify.Core.Options.LimitsOptions
            {
                DisableRateLimiting = false,
                VerifyRequestsPerSecond = 1,
                VerifyBurst = 1
            }));
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        using (var enroll = TestApiClient.EnrollRequest("rate-user", "persona-alpha").WithBearer(tenant.ApiKey))
        {
            (await client.SendAsync(enroll)).EnsureSuccessStatusCode();
        }

        using (var first = TestApiClient.VerifyRequest("rate-user", "persona-alpha").WithBearer(tenant.ApiKey))
        {
            using var firstResponse = await client.SendAsync(first);
            Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        }

        using var second = TestApiClient.VerifyRequest("rate-user", "persona-alpha").WithBearer(tenant.ApiKey);
        using var secondResponse = await client.SendAsync(second);

        Assert.Equal(HttpStatusCode.TooManyRequests, secondResponse.StatusCode);
        Assert.True(secondResponse.Headers.RetryAfter is not null);
        Assert.Equal("rate_limited", (await ReadErrorAsync(secondResponse)).Error.Code);
    }

    [Fact]
    public async Task Liveness_MismatchedBoundary_Returns400InsteadOfServerError()
    {
        using var factory = new FaceVerifyApiFactory();
        using var client = factory.CreateClient();
        var tenant = await TestApiClient.CreateTenantAsync(client);

        const string body =
            "--actual-boundary\r\n" +
            "Content-Disposition: form-data; name=\"image\"; filename=\"face.png\"\r\n" +
            "Content-Type: image/png\r\n\r\n" +
            "not-an-image\r\n" +
            "--actual-boundary--\r\n";

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/liveness")
        {
            Content = new StringContent(body)
        };
        request.Content.Headers.ContentType =
            System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                "multipart/form-data; boundary=a-different-boundary");
        request.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", tenant.ApiKey);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", (await ReadErrorAsync(response)).Error.Code);
    }

    private static HttpRequestMessage CreateKeyRequest(
        Guid tenantId,
        string name,
        string[] scopes,
        DateTimeOffset? expiresAt)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/admin/tenants/{tenantId}/keys")
        {
            Content = JsonContent.Create(new { name, scopes, expiresAt })
        };
        request.Headers.Add("X-Admin-Key", FaceVerifyApiFactory.AdminKey);
        return request;
    }

    private static async Task<ErrorResponse> ReadErrorAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<ErrorResponse>(TestApiClient.Json))!;
}
