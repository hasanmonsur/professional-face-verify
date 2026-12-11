namespace FaceVerify.Client.Options;

/// <summary>
/// Connection settings for the FaceVerify API. The API key is a tenant key (it must carry the
/// scopes the page needs: <c>subjects:write</c>, <c>subjects:read</c>, and/or <c>verify</c>).
/// Supply it through user-secrets, an environment variable (<c>FaceVerifyApi__ApiKey</c>), or
/// your platform's secret store - never commit it to appsettings.
/// </summary>
public sealed class FaceVerifyApiOptions
{
    public const string SectionName = "FaceVerifyApi";

    public string BaseUrl { get; set; } = "http://127.0.0.1:5080";

    public string ApiKey { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Sends the API's development-only <c>X-Dev-*</c> headers so the mock engine can be driven
    /// from the UI. Never enable this against a production API.
    /// </summary>
    public bool EnableDevHeaders { get; set; }

    public string? DefaultDevPersona { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>Key prefix only: the first 20 characters are <c>fv_</c> + 16 hex, no secret.</summary>
    public string MaskedApiKey => string.IsNullOrWhiteSpace(ApiKey)
        ? "(not configured)"
        : ApiKey.Length <= 20 ? "****" : ApiKey[..20] + "...";
}
