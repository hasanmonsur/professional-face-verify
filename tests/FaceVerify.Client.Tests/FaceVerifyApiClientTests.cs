using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FaceVerify.Client.Models;
using FaceVerify.Client.Options;
using FaceVerify.Client.Services;
using FaceVerify.TestSupport;

namespace FaceVerify.Client.Tests;

public sealed class FaceVerifyApiClientTests : IClassFixture<ClientApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ClientApiFactory _factory;

    public FaceVerifyApiClientTests(ClientApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Enroll_ThenVerify_SamePersonaMatches()
    {
        var client = await CreateClientAsync();

        var enrolled = await client.EnrollAsync(
            EnrollFor("client-user", "persona-alpha"),
            CancellationToken.None);

        Assert.True(enrolled.Success, enrolled.Error?.Message);
        Assert.Equal("client-user", enrolled.Value!.ExternalId);
        Assert.Equal(1, enrolled.Value.ImagesAccepted);
        Assert.Equal("mock", enrolled.Value.Engine.Split('@')[0]);

        var verified = await client.VerifyAsync(
            new VerifyInput(
                "client-user",
                Image(TestImages.Png(640, 480)),
                Threshold: null,
                RequireLiveness: false,
                DevPersona: "persona-alpha",
                DevLiveness: null),
            CancellationToken.None);

        Assert.True(verified.Success);
        Assert.True(verified.Value!.Verified);
        Assert.Equal("match", verified.Value.Reason);
        Assert.Equal(enrolled.Value.SubjectId, verified.Value.SubjectId);
    }

    [Fact]
    public async Task Verify_DifferentPersona_DoesNotMatch()
    {
        var client = await CreateClientAsync();
        var enrolled = await client.EnrollAsync(
            EnrollFor("client-impostor", "persona-alpha"),
            CancellationToken.None);
        Assert.True(enrolled.Success, enrolled.Error?.Message);

        var verified = await client.VerifyAsync(
            new VerifyInput(
                "client-impostor",
                Image(TestImages.Png(641, 480)),
                Threshold: null,
                RequireLiveness: false,
                DevPersona: "persona-beta",
                DevLiveness: null),
            CancellationToken.None);

        Assert.True(verified.Success);
        Assert.False(verified.Value!.Verified);
        Assert.Equal("threshold_exceeded", verified.Value.Reason);
        Assert.True(verified.Value.Similarity < verified.Value.Threshold);
    }

    [Fact]
    public async Task Verify_WithoutPersona_DifferentImage_DoesNotMatch()
    {
        var client = await CreateClientAsync();
        var enrolledImage = TestImages.Png(640, 480);
        var differentImage = TestImages.Png(641, 481);

        var enrolled = await client.EnrollAsync(
            new EnrollInput(
                "client-image-identity",
                DisplayName: "Client Test",
                Consent: true,
                ConsentVersion: "v1",
                Replace: false,
                [Image(enrolledImage)],
                DevPersona: null),
            CancellationToken.None);
        Assert.True(enrolled.Success, enrolled.Error?.Message);

        var different = await client.VerifyAsync(
            new VerifyInput(
                "client-image-identity",
                Image(differentImage),
                Threshold: null,
                RequireLiveness: false,
                DevPersona: null,
                DevLiveness: null),
            CancellationToken.None);

        Assert.True(different.Success, different.Error?.Message);
        Assert.False(different.Value!.Verified);
        Assert.Equal("threshold_exceeded", different.Value.Reason);
    }

    [Fact]
    public async Task Liveness_SpoofedProbe_IsReportedAsSpoof()
    {
        var client = await CreateClientAsync();

        var result = await client.CheckLivenessAsync(
            new LivenessInput(
                Image(TestImages.Png(640, 480)),
                DevPersona: "persona-alpha",
                DevLiveness: false),
            CancellationToken.None);

        Assert.True(result.Success, result.Error?.Message);
        Assert.False(result.Value!.Passed);
        Assert.Equal("spoof_detected", result.Value.Reason);
        Assert.False(string.IsNullOrEmpty(result.Value.RequestId));
    }

    [Fact]
    public async Task LookupAndDelete_RoundTrip()
    {
        var client = await CreateClientAsync();
        var enrolled = await client.EnrollAsync(
            EnrollFor("client-delete", "persona-alpha"),
            CancellationToken.None);
        Assert.True(enrolled.Success, enrolled.Error?.Message);

        var subject = await client.GetSubjectAsync("client-delete", CancellationToken.None);
        Assert.True(subject.Success);
        Assert.Equal("v1", subject.Value!.ConsentVersion);
        Assert.Equal(1, subject.Value.ImagesCount);

        var deleted = await client.DeleteSubjectAsync("client-delete", CancellationToken.None);
        Assert.True(deleted.Success);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var missing = await client.GetSubjectAsync("client-delete", CancellationToken.None);
        Assert.False(missing.Success);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("not_found", missing.Error!.Code);
        Assert.False(string.IsNullOrEmpty(missing.Error.RequestId));
    }

    [Fact]
    public async Task Enroll_DuplicateWithoutReplace_SurfacesConflict()
    {
        var client = await CreateClientAsync();
        var first = await client.EnrollAsync(
            EnrollFor("client-duplicate", "persona-alpha"),
            CancellationToken.None);
        Assert.True(first.Success, first.Error?.Message);

        var duplicate = await client.EnrollAsync(
            EnrollFor("client-duplicate", "persona-alpha"),
            CancellationToken.None);

        Assert.False(duplicate.Success);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("subject_exists", duplicate.Error!.Code);
        Assert.False(string.IsNullOrEmpty(duplicate.Error.RequestId));
    }

    [Fact]
    public async Task MissingApiKey_FailsBeforeSendingRequest()
    {
        var http = _factory.CreateClient();
        var client = new FaceVerifyApiClient(
            http,
            Microsoft.Extensions.Options.Options.Create(new FaceVerifyApiOptions { ApiKey = string.Empty }));

        var result = await client.GetSubjectAsync("anything", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("client_not_configured", result.Error!.Code);
    }

    [Fact]
    public async Task UnreachableApi_ReturnsStructuredTransportError()
    {
        using var handler = new UnreachableHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:9/") };
        var client = new FaceVerifyApiClient(
            http,
            Microsoft.Extensions.Options.Options.Create(new FaceVerifyApiOptions
            {
                BaseUrl = "http://127.0.0.1:9",
                ApiKey = "fv_0000000000000000_invalid",
                TimeoutSeconds = 5
            }));

        var result = await client.VerifyAsync(
            new VerifyInput(
                "nobody",
                Image(TestImages.Png(640, 480)),
                Threshold: null,
                RequireLiveness: false,
                DevPersona: null,
                DevLiveness: null),
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("api_unreachable", result.Error!.Code);
        Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
    }

    [Fact]
    public async Task Diagnose_EnrolledSamePersona_ShowsMatch()
    {
        var client = await CreateClientAsync();
        var enrolled = await client.EnrollAsync(
            EnrollFor("client-diagnose-match", "persona-alpha"),
            CancellationToken.None);
        Assert.True(enrolled.Success, enrolled.Error?.Message);

        var diagnose = await client.DiagnoseAsync(
            new DiagnoseInput(
                "client-diagnose-match",
                Image(TestImages.Png(640, 480)),
                Threshold: null,
                RequireLiveness: false,
                DevPersona: "persona-alpha",
                DevLiveness: null),
            CancellationToken.None);

        Assert.True(diagnose.Success, diagnose.Error?.Message);
        var d = diagnose.Value!;
        Assert.True(d.SubjectFound);
        Assert.True(d.EngineCompatible);
        Assert.True(d.TemplateReadable);
        Assert.True(d.Decision.Verified);
        Assert.Equal("match", d.Decision.Reason);
        Assert.NotNull(d.Distance);
        Assert.True(d.Distance.WithinThreshold);
        Assert.False(string.IsNullOrEmpty(d.RequestId));
        Assert.NotEmpty(d.Suggestions);
    }

    [Fact]
    public async Task Diagnose_DifferentPersona_ShowsThresholdExceeded()
    {
        var client = await CreateClientAsync();
        var enrolled = await client.EnrollAsync(
            EnrollFor("client-diagnose-mismatch", "persona-alpha"),
            CancellationToken.None);
        Assert.True(enrolled.Success, enrolled.Error?.Message);

        var diagnose = await client.DiagnoseAsync(
            new DiagnoseInput(
                "client-diagnose-mismatch",
                Image(TestImages.Png(641, 480)),
                Threshold: null,
                RequireLiveness: false,
                DevPersona: "persona-beta",
                DevLiveness: null),
            CancellationToken.None);

        Assert.True(diagnose.Success, diagnose.Error?.Message);
        var d = diagnose.Value!;
        Assert.True(d.SubjectFound);
        Assert.False(d.Decision.Verified);
        Assert.Equal("threshold_exceeded", d.Decision.Reason);
        Assert.NotNull(d.Distance);
        Assert.False(d.Distance.WithinThreshold);
        Assert.Contains(d.Suggestions, s => s.Contains("different person", StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrEmpty(d.RequestId));
    }

    [Fact]
    public async Task Diagnose_UnknownSubject_ReportsNotFound()
    {
        var client = await CreateClientAsync();

        var diagnose = await client.DiagnoseAsync(
            new DiagnoseInput(
                "client-diagnose-unknown",
                Image(TestImages.Png(640, 480)),
                Threshold: null,
                RequireLiveness: false,
                DevPersona: "persona-alpha",
                DevLiveness: null),
            CancellationToken.None);

        Assert.True(diagnose.Success, diagnose.Error?.Message);
        var d = diagnose.Value!;
        Assert.False(d.SubjectFound);
        Assert.Null(d.SubjectEngineId);
        Assert.False(d.EngineCompatible);
        Assert.False(d.TemplateReadable);
        Assert.Null(d.Distance);
        Assert.False(d.Decision.Verified);
        Assert.Equal("subject_not_found", d.Decision.Reason);
        Assert.NotEmpty(d.Decision.Blockers);
        Assert.NotEmpty(d.Suggestions);
        Assert.False(string.IsNullOrEmpty(d.RequestId));
    }

    [Fact]
    public async Task Diagnose_MissingApiKey_FailsBeforeSendingRequest()
    {
        var http = _factory.CreateClient();
        var client = new FaceVerifyApiClient(
            http,
            Microsoft.Extensions.Options.Options.Create(new FaceVerifyApiOptions { ApiKey = string.Empty }));

        var result = await client.DiagnoseAsync(
            new DiagnoseInput(
                "anything",
                Image(TestImages.Png(640, 480)),
                Threshold: null,
                RequireLiveness: false,
                DevPersona: null,
                DevLiveness: null),
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("client_not_configured", result.Error!.Code);
    }

    private async Task<FaceVerifyApiClient> CreateClientAsync()
    {
        var apiKey = await CreateApiKeyAsync();
        var http = _factory.CreateClient();
        return new FaceVerifyApiClient(
            http,
            Microsoft.Extensions.Options.Options.Create(new FaceVerifyApiOptions
            {
                BaseUrl = http.BaseAddress!.ToString(),
                ApiKey = apiKey,
                EnableDevHeaders = true,
                TimeoutSeconds = 30
            }));
    }

    private async Task<string> CreateApiKeyAsync()
    {
        using var admin = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/tenants")
        {
            Content = JsonContent.Create(new { name = $"client-test-{Guid.NewGuid():N}" })
        };
        request.Headers.Add("X-Admin-Key", TestSecrets.AdminKey);

        using var response = await admin.SendAsync(request, CancellationToken.None);
        response.EnsureSuccessStatusCode();

        var tenant = await response.Content.ReadFromJsonAsync<TenantCredentials>(
            Json,
            CancellationToken.None);

        return tenant!.ApiKey;
    }

    private static EnrollInput EnrollFor(string externalId, string? persona) => new(
        externalId,
        DisplayName: "Client Test",
        Consent: true,
        ConsentVersion: "v1",
        Replace: false,
        [Image(TestImages.Png(640, 480))],
        DevPersona: persona);

    private static UploadFile Image(byte[] content) => new("face.png", "image/png", content);

    private sealed record TenantCredentials(Guid TenantId, string ApiKey, string KeyPrefix, string[] Scopes);

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(
                new HttpRequestException("No connection could be made because the target machine actively refused it."));
    }
}
