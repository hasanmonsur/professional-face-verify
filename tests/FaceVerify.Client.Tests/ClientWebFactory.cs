using System.Net.Http.Json;
using System.Text.Json;
using FaceVerify.Client.Services;
using FaceVerify.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FaceVerify.Client.Tests;

/// <summary>
/// Hosts the real Razor Pages client and points its typed API client at an in-memory FaceVerify
/// API host. Page tests therefore cover form binding, antiforgery, validation, the typed client,
/// multipart upload, and result rendering inside one request.
/// </summary>
public sealed class ClientWebFactory : WebApplicationFactory<Program>
{
    private readonly ClientApiFactory _api = new();
    private readonly string _apiKey;

    public ClientWebFactory() => _apiKey = CreateApiKeyAsync().GetAwaiter().GetResult();

    public string ApiKey => _apiKey;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FaceVerifyApi:BaseUrl"] = "http://localhost",
                ["FaceVerifyApi:ApiKey"] = _apiKey,
                ["FaceVerifyApi:TimeoutSeconds"] = "30",
                ["FaceVerifyApi:EnableDevHeaders"] = "true",
                ["Logging:LogLevel:Default"] = "Warning"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient<FaceVerifyApiClient>()
                .ConfigurePrimaryHttpMessageHandler(() => _api.Server.CreateHandler());
        });
    }

    private async Task<string> CreateApiKeyAsync()
    {
        using var admin = _api.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/tenants")
        {
            Content = JsonContent.Create(new { name = $"client-ui-{Guid.NewGuid():N}" })
        };
        request.Headers.Add("X-Admin-Key", TestSecrets.AdminKey);

        using var response = await admin.SendAsync(request);
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("apiKey").GetString()!;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _api.Dispose();
        }

        base.Dispose(disposing);
    }
}
