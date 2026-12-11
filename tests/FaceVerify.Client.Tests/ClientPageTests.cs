using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using FaceVerify.TestSupport;

namespace FaceVerify.Client.Tests;

public sealed class ClientPageTests : IClassFixture<ClientWebFactory>
{
    private readonly ClientWebFactory _factory;

    public ClientPageTests(ClientWebFactory factory) => _factory = factory;

    [Fact]
    public async Task Index_ShowsApiHealthAndMaskedKey()
    {
        var client = _factory.CreateClient();

        var html = await client.GetStringAsync("/", CancellationToken.None);

        Assert.Contains("FaceVerify client integration", html);
        Assert.Contains("Live: live", html);
        Assert.Contains("fv_", html);
        Assert.DoesNotContain(_factory.ApiKey, html);
    }

    [Fact]
    public async Task Enroll_ThenVerify_SamePersonaVerifies()
    {
        var client = _factory.CreateClient();
        var externalId = UniqueId("flow");

        var enrollHtml = await PostEnrollAsync(client, externalId, "persona-alpha");
        Assert.Contains("Images accepted", enrollHtml);
        Assert.Contains(externalId, enrollHtml);

        var verifyHtml = await PostVerifyAsync(client, externalId, "persona-alpha");
        Assert.Contains("<strong>Verified</strong>", verifyHtml);
        Assert.Contains("match", verifyHtml);
    }

    [Fact]
    public async Task Verify_DifferentPersonaShowsNotVerified()
    {
        var client = _factory.CreateClient();
        var externalId = UniqueId("mismatch");
        await PostEnrollAsync(client, externalId, "persona-alpha");

        var verifyHtml = await PostVerifyAsync(client, externalId, "persona-beta");

        Assert.Contains("Not verified", verifyHtml);
        Assert.Contains("threshold_exceeded", verifyHtml);
    }

    [Fact]
    public async Task Liveness_SpoofSimulationShowsSpoof()
    {
        var client = _factory.CreateClient();
        var token = await TokenAsync(client, "/Liveness");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(token), "__RequestVerificationToken");
        form.Add(FilePart(TestImages.Png(640, 480)), "Form.Image", "face.png");
        form.Add(new StringContent("persona-alpha"), "Form.DevPersona");
        form.Add(new StringContent("spoof"), "Form.DevLiveness");

        using var response = await client.PostAsync("/Liveness", form, CancellationToken.None);
        var html = await response.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Spoof suspected", html);
        Assert.Contains("spoof_detected", html);
    }

    [Fact]
    public async Task Enroll_WithoutConsentShowsValidationError()
    {
        var client = _factory.CreateClient();
        var token = await TokenAsync(client, "/Enroll");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(token), "__RequestVerificationToken");
        form.Add(new StringContent(UniqueId("consent")), "Form.ExternalId");
        form.Add(new StringContent("v1"), "Form.ConsentVersion");
        form.Add(new StringContent("false"), "Form.Consent");
        form.Add(FilePart(TestImages.Png(640, 480)), "Form.Images", "face.png");

        using var response = await client.PostAsync("/Enroll", form, CancellationToken.None);
        var html = await response.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Consent must be confirmed", html);
    }

    [Fact]
    public async Task Subject_LookupThenDeleteShowsMetadataAndDeletion()
    {
        var client = _factory.CreateClient();
        var externalId = UniqueId("subject");
        await PostEnrollAsync(client, externalId, "persona-alpha");

        var lookupToken = await TokenAsync(client, "/Subject");
        using var lookup = new MultipartFormDataContent();
        lookup.Add(new StringContent(lookupToken), "__RequestVerificationToken");
        lookup.Add(new StringContent(externalId), "Form.ExternalId");

        using var lookupResponse = await client.PostAsync(
            "/Subject?handler=Lookup",
            lookup,
            CancellationToken.None);
        var lookupHtml = await lookupResponse.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, lookupResponse.StatusCode);
        Assert.Contains("Client UI", lookupHtml);
        Assert.Contains(externalId, lookupHtml);

        var deleteToken = await TokenAsync(client, "/Subject");
        using var delete = new MultipartFormDataContent();
        delete.Add(new StringContent(deleteToken), "__RequestVerificationToken");
        delete.Add(new StringContent(externalId), "Form.ExternalId");

        using var deleteResponse = await client.PostAsync(
            "/Subject?handler=Delete",
            delete,
            CancellationToken.None);
        var deleteHtml = await deleteResponse.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        Assert.Contains("Deleted subject", deleteHtml);
    }

    private static async Task<string> PostEnrollAsync(
        HttpClient client,
        string externalId,
        string persona)
    {
        var token = await TokenAsync(client, "/Enroll");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(token), "__RequestVerificationToken");
        form.Add(new StringContent(externalId), "Form.ExternalId");
        form.Add(new StringContent("Client UI"), "Form.DisplayName");
        form.Add(new StringContent("v1"), "Form.ConsentVersion");
        form.Add(new StringContent("true"), "Form.Consent");
        form.Add(new StringContent("false"), "Form.Replace");
        form.Add(new StringContent(persona), "Form.DevPersona");
        form.Add(FilePart(TestImages.Png(640, 480)), "Form.Images", "face.png");

        using var response = await client.PostAsync(
            "/Enroll",
            form,
            CancellationToken.None);
        var html = await response.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return html;
    }

    private static async Task<string> PostVerifyAsync(
        HttpClient client,
        string externalId,
        string persona)
    {
        var token = await TokenAsync(client, "/Verify");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(token), "__RequestVerificationToken");
        form.Add(new StringContent(externalId), "Form.ExternalId");
        form.Add(new StringContent("false"), "Form.RequireLiveness");
        form.Add(new StringContent(persona), "Form.DevPersona");
        form.Add(new StringContent("auto"), "Form.DevLiveness");
        form.Add(FilePart(TestImages.Png(640, 480)), "Form.Image", "face.png");

        using var response = await client.PostAsync(
            "/Verify",
            form,
            CancellationToken.None);
        var html = await response.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return html;
    }

    private static async Task<string> TokenAsync(HttpClient client, string path)
    {
        var html = await client.GetStringAsync(path, CancellationToken.None);
        var match = Regex.Match(
            html,
            "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");

        Assert.True(match.Success, $"Antiforgery token was not rendered on {path}.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static ByteArrayContent FilePart(byte[] content)
    {
        var part = new ByteArrayContent(content);
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return part;
    }

    private static string UniqueId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";
}
