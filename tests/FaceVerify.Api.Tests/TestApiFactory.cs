using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FaceVerify.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FaceVerify.Api.Tests.TestSupport;

public sealed class FaceVerifyApiFactory : WebApplicationFactory<Program>
{
    public const string AdminKey = TestSecrets.AdminKey;
    public const string KeyBase64 = TestSecrets.KeyBase64;
    public const string PepperBase64 = TestSecrets.PepperBase64;
    public const string AuditHmacBase64 = TestSecrets.AuditHmacBase64;

    private readonly Action<IServiceCollection>? _configureServices;

    /// <summary>
    /// Per-test service overrides. Configuration added through <c>ConfigureAppConfiguration</c>
    /// is applied after <c>Program</c> has already registered its option singletons, so option
    /// overrides must be applied to the service collection instead.
    /// </summary>
    public FaceVerifyApiFactory(Action<IServiceCollection>? configureServices = null)
        => _configureServices = configureServices;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Mode"] = "InMemory",
                ["Storage:AutoMigrate"] = "false",
                ["Engine:Mode"] = "Mock",
                ["Engine:ModelId"] = "mock",
                ["Engine:EmbeddingDimension"] = "512",
                ["Engine:SupportsLiveness"] = "true",
                ["Engine:CommercialUseAcknowledged"] = "true",
                ["Security:Keys:1"] = KeyBase64,
                ["Security:CurrentKekVersion"] = "1",
                ["Security:ApiKeyPepperBase64"] = PepperBase64,
                ["Security:AuditHmacBase64"] = AuditHmacBase64,
                ["Security:AdminKey"] = AdminKey,
                ["Security:AdminKeySha256"] = "",
                ["Face:MatchThreshold"] = "0.35",
                ["Face:RequireLivenessOnVerify"] = "false",
                ["Face:Enrollment:MinImages"] = "1",
                ["Face:Enrollment:MaxImages"] = "5",
                ["Face:Enrollment:RequireLiveness"] = "false",
                ["Face:Enrollment:MinPairwiseSimilarity"] = "0.5",
                ["Limits:DisableRateLimiting"] = "true",
                ["Audit:Enabled"] = "false",
                ["Logging:LogLevel:Default"] = "Warning"
            });
        });

        if (_configureServices is not null)
        {
            builder.ConfigureTestServices(_configureServices);
        }
    }
}

public static class TestApiClient
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<TenantCredentials> CreateTenantAsync(HttpClient client, string name = "test-tenant")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/tenants")
        {
            Content = JsonContent.Create(new { name })
        };
        request.Headers.Add("X-Admin-Key", FaceVerifyApiFactory.AdminKey);

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<TenantCredentials>(Json);
        return body ?? throw new InvalidOperationException("Tenant response was empty.");
    }

    public static async Task<TenantCredentials> CreateTenantWithKeyAsync(
        HttpClient client,
        string[] scopes,
        string name = "test-tenant")
    {
        var bootstrap = await CreateTenantAsync(client, name);
        var key = await CreateKeyAsync(client, bootstrap.TenantId, scopes);
        return bootstrap with { ApiKey = key.ApiKey, KeyPrefix = key.KeyPrefix };
    }

    public static async Task<IssuedKey> CreateKeyAsync(
        HttpClient client,
        Guid tenantId,
        string[] scopes,
        string name = "scoped")
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/admin/tenants/{tenantId}/keys")
        {
            Content = JsonContent.Create(new { name, scopes })
        };
        request.Headers.Add("X-Admin-Key", FaceVerifyApiFactory.AdminKey);

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<IssuedKey>(Json)
            ?? throw new InvalidOperationException("Key response was empty.");
    }

    public static HttpRequestMessage WithBearer(this HttpRequestMessage request, string apiKey)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    public static HttpRequestMessage WithAdmin(this HttpRequestMessage request)
    {
        request.Headers.Add("X-Admin-Key", FaceVerifyApiFactory.AdminKey);
        return request;
    }

    public static HttpRequestMessage EnrollRequest(
        string externalId,
        string? persona,
        string? displayName = "Test Subject",
        bool consent = true,
        string consentVersion = "v1",
        bool replace = false,
        int faceCount = 1,
        byte[]? image = null)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(externalId), "externalId");
        form.Add(new StringContent(consent ? "true" : "false"), "consent");
        form.Add(new StringContent(consentVersion), "consentVersion");
        form.Add(new StringContent(replace ? "true" : "false"), "replace");
        if (displayName is not null)
        {
            form.Add(new StringContent(displayName), "displayName");
        }

        AddImage(form, image ?? TestImages.Png(640, 480));

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/subjects") { Content = form };
        return request.WithDev(persona, faceCount: faceCount);
    }

    public static HttpRequestMessage EnrollRequestWithImages(
        string externalId,
        IReadOnlyList<byte[]> images,
        string? persona = null,
        string? displayName = "Test Subject",
        bool consent = true,
        string consentVersion = "v1",
        bool replace = false)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(externalId), "externalId");
        form.Add(new StringContent(consent ? "true" : "false"), "consent");
        form.Add(new StringContent(consentVersion), "consentVersion");
        form.Add(new StringContent(replace ? "true" : "false"), "replace");
        if (displayName is not null)
        {
            form.Add(new StringContent(displayName), "displayName");
        }

        foreach (var image in images)
        {
            AddImage(form, image);
        }

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/subjects") { Content = form };
        return request.WithDev(persona);
    }

    public static HttpRequestMessage VerifyRequest(
        string externalId,
        string? persona,
        string? requireLiveness = null,
        float? threshold = null,
        bool spoof = false,
        int faceCount = 1,
        byte[]? image = null)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(externalId), "externalId");
        if (threshold is { } value)
        {
            form.Add(new StringContent(value.ToString(CultureInfo.InvariantCulture)), "threshold");
        }

        if (requireLiveness is not null)
        {
            form.Add(new StringContent(requireLiveness), "requireLiveness");
        }

        AddImage(form, image ?? TestImages.Png(640, 480));

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/verify") { Content = form };
        return request.WithDev(persona, spoof ? false : true, faceCount);
    }

    public static HttpRequestMessage LivenessRequest(bool spoof, string? persona = "persona-alpha", byte[]? image = null)
    {
        var form = new MultipartFormDataContent();
        AddImage(form, image ?? TestImages.Png(640, 480));

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/liveness") { Content = form };
        return request.WithDev(persona, spoof ? false : true);
    }

    public static HttpRequestMessage WithDev(
        this HttpRequestMessage request,
        string? persona,
        bool? liveness = null,
        int? faceCount = null)
    {
        if (!string.IsNullOrEmpty(persona))
        {
            request.Headers.Add("X-Dev-Face-Key", persona);
        }

        if (liveness is { } live)
        {
            request.Headers.Add("X-Dev-Liveness", live ? "true" : "false");
        }

        if (faceCount is { } faces)
        {
            request.Headers.Add("X-Dev-Faces", faces.ToString(CultureInfo.InvariantCulture));
        }

        return request;
    }

    private static void AddImage(MultipartFormDataContent form, byte[] bytes)
    {
        var image = new ByteArrayContent(bytes);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "image", "face.png");
    }
}

public sealed record TenantCredentials(Guid TenantId, string ApiKey, string KeyPrefix, string[] Scopes);
public sealed record IssuedKey(Guid KeyId, Guid TenantId, string ApiKey, string KeyPrefix, string[] Scopes);
