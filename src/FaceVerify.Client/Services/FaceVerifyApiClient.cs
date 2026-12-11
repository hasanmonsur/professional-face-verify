using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FaceVerify.Client.Models;
using FaceVerify.Client.Options;
using Microsoft.Extensions.Options;

namespace FaceVerify.Client.Services;

/// <summary>
/// Typed HTTP client for the FaceVerify API. Every call is a real network request: the client
/// builds the same multipart bodies a third-party integration would, forwards the tenant API key,
/// and surfaces the API's structured error envelope (code, message, request id) to the UI.
/// </summary>
public sealed class FaceVerifyApiClient
{
    private const string SubjectPath = "v1/subjects";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly FaceVerifyApiOptions _options;

    public FaceVerifyApiClient(HttpClient http, IOptions<FaceVerifyApiOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    public Task<ApiResult<HealthResponse>> CheckHealthAsync(CancellationToken cancellationToken)
        => SendAsync<HealthResponse>(
            new HttpRequestMessage(HttpMethod.Get, "health/live"),
            requireApiKey: false,
            cancellationToken);

    public async Task<ApiResult<EnrollResponse>> EnrollAsync(
        EnrollInput input,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(input.ExternalId), "externalId");
        form.Add(new StringContent(input.Consent ? "true" : "false"), "consent");
        form.Add(new StringContent(input.ConsentVersion), "consentVersion");
        form.Add(new StringContent(input.Replace ? "true" : "false"), "replace");

        if (!string.IsNullOrWhiteSpace(input.DisplayName))
        {
            form.Add(new StringContent(input.DisplayName), "displayName");
        }

        foreach (var image in input.Images)
        {
            AddImage(form, image);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, SubjectPath) { Content = form };
        AddDevHeaders(request, input.DevPersona);
        return await SendAsync<EnrollResponse>(request, requireApiKey: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<ApiResult<SubjectResponse>> GetSubjectAsync(
        string externalId,
        CancellationToken cancellationToken)
        => SendAsync<SubjectResponse>(
            new HttpRequestMessage(HttpMethod.Get, SubjectUrl(externalId)),
            requireApiKey: true,
            cancellationToken);

    public Task<ApiResult> DeleteSubjectAsync(string externalId, CancellationToken cancellationToken)
        => SendAsync(
            new HttpRequestMessage(HttpMethod.Delete, SubjectUrl(externalId)),
            requireApiKey: true,
            cancellationToken);

    public async Task<ApiResult<VerifyResponse>> VerifyAsync(
        VerifyInput input,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(input.ExternalId), "externalId");
        form.Add(new StringContent(input.RequireLiveness ? "true" : "false"), "requireLiveness");

        if (input.Threshold is { } threshold)
        {
            form.Add(
                new StringContent(threshold.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
                "threshold");
        }

        AddImage(form, input.Image);

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/verify") { Content = form };
        AddDevHeaders(request, input.DevPersona, input.DevLiveness);
        return await SendAsync<VerifyResponse>(request, requireApiKey: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ApiResult<LivenessResponse>> CheckLivenessAsync(
        LivenessInput input,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        AddImage(form, input.Image);

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/liveness") { Content = form };
        AddDevHeaders(request, input.DevPersona, input.DevLiveness);
        return await SendAsync<LivenessResponse>(request, requireApiKey: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ApiResult<DiagnoseResponse>> DiagnoseAsync(
        DiagnoseInput input,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(input.ExternalId), "externalId");
        form.Add(new StringContent(input.RequireLiveness ? "true" : "false"), "requireLiveness");

        if (input.Threshold is { } threshold)
        {
            form.Add(
                new StringContent(threshold.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
                "threshold");
        }

        AddImage(form, input.Image);

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/verify/diagnose") { Content = form };
        AddDevHeaders(request, input.DevPersona, input.DevLiveness);
        return await SendAsync<DiagnoseResponse>(request, requireApiKey: true, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ApiResult<T>> SendAsync<T>(
        HttpRequestMessage request,
        bool requireApiKey,
        CancellationToken cancellationToken)
    {
        if (requireApiKey && !_options.IsConfigured)
        {
            return ApiResults.Fail<T>(
                new ApiError(
                    "client_not_configured",
                    "No FaceVerify API key is configured. Set FaceVerifyApi:ApiKey through " +
                    "user-secrets or the FaceVerifyApi__ApiKey environment variable.",
                    null),
                HttpStatusCode.InternalServerError);
        }

        if (requireApiKey)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }

        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return ApiResults.Fail<T>(await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false), response.StatusCode);
            }

            var value = await response.Content
                .ReadFromJsonAsync<T>(Json, cancellationToken)
                .ConfigureAwait(false);

            return value is null
                ? ApiResults.Fail<T>(
                    new ApiError("invalid_response", "The API returned an empty response.", RequestId(response)),
                    response.StatusCode)
                : ApiResults.Ok(value, response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResults.Fail<T>(
                new ApiError(
                    "timeout",
                    $"The FaceVerify API did not respond within {_options.TimeoutSeconds}s.",
                    null),
                HttpStatusCode.GatewayTimeout);
        }
        catch (HttpRequestException exception)
        {
            return ApiResults.Fail<T>(
                new ApiError(
                    "api_unreachable",
                    $"Could not reach the FaceVerify API at {_options.BaseUrl}: {exception.Message}",
                    null),
                HttpStatusCode.BadGateway);
        }
        catch (JsonException exception)
        {
            return ApiResults.Fail<T>(
                new ApiError("invalid_response", $"The API response could not be parsed: {exception.Message}", null),
                HttpStatusCode.BadGateway);
        }
    }

    private async Task<ApiResult> SendAsync(
        HttpRequestMessage request,
        bool requireApiKey,
        CancellationToken cancellationToken)
    {
        if (requireApiKey && !_options.IsConfigured)
        {
            return ApiResult.Fail(
                new ApiError(
                    "client_not_configured",
                    "No FaceVerify API key is configured. Set FaceVerifyApi:ApiKey through " +
                    "user-secrets or the FaceVerifyApi__ApiKey environment variable.",
                    null),
                HttpStatusCode.InternalServerError);
        }

        if (requireApiKey)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }

        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            return response.IsSuccessStatusCode
                ? ApiResult.Ok(response.StatusCode)
                : ApiResult.Fail(await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false), response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ApiResult.Fail(
                new ApiError(
                    "timeout",
                    $"The FaceVerify API did not respond within {_options.TimeoutSeconds}s.",
                    null),
                HttpStatusCode.GatewayTimeout);
        }
        catch (HttpRequestException exception)
        {
            return ApiResult.Fail(
                new ApiError(
                    "api_unreachable",
                    $"Could not reach the FaceVerify API at {_options.BaseUrl}: {exception.Message}",
                    null),
                HttpStatusCode.BadGateway);
        }
    }

    private static async Task<ApiError> ReadErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var envelope = await response.Content
                .ReadFromJsonAsync<ErrorEnvelope>(Json, cancellationToken)
                .ConfigureAwait(false);

            if (envelope?.Error is { } error)
            {
                return new ApiError(
                    error.Code,
                    error.Message,
                    string.IsNullOrEmpty(error.RequestId) ? RequestId(response) : error.RequestId);
            }
        }
        catch (JsonException)
        {
            // Fall through to the generic error below.
        }
        catch (NotSupportedException)
        {
            // Non-JSON content type.
        }

        return new ApiError(
            "http_error",
            $"The FaceVerify API returned {(int)response.StatusCode} {response.ReasonPhrase}.",
            RequestId(response));
    }

    private static string? RequestId(HttpResponseMessage response)
        => response.Headers.TryGetValues("X-Request-Id", out var values)
            ? values.FirstOrDefault()
            : null;

    private static void AddImage(MultipartFormDataContent form, UploadFile file)
    {
        var part = new ByteArrayContent(file.Content);
        part.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);
        form.Add(part, "image", file.FileName);
    }

    private void AddDevHeaders(HttpRequestMessage request, string? persona, bool? liveness = null)
    {
        if (!_options.EnableDevHeaders)
        {
            return;
        }

        var effectivePersona = string.IsNullOrWhiteSpace(persona) ? _options.DefaultDevPersona : persona;
        if (!string.IsNullOrWhiteSpace(effectivePersona))
        {
            request.Headers.TryAddWithoutValidation("X-Dev-Face-Key", effectivePersona);
        }

        if (liveness is { } value)
        {
            request.Headers.TryAddWithoutValidation("X-Dev-Liveness", value ? "true" : "false");
        }
    }

    private static string SubjectUrl(string externalId)
        => $"{SubjectPath}/{externalId.Trim()}";
}
