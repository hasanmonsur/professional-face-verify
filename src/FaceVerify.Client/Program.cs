using FaceVerify.Client.Options;
using FaceVerify.Client.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();

builder.Services
    .AddOptions<FaceVerifyApiOptions>()
    .Bind(builder.Configuration.GetSection(FaceVerifyApiOptions.SectionName))
    .Validate(
        options => Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
        "FaceVerifyApi:BaseUrl must be an absolute http(s) URL.")
    .Validate(
        options => options.TimeoutSeconds is >= 1 and <= 300,
        "FaceVerifyApi:TimeoutSeconds must be between 1 and 300.")
    .ValidateOnStart();

builder.Services.AddHttpClient<FaceVerifyApiClient>((serviceProvider, http) =>
{
    var options = serviceProvider.GetRequiredService<IOptions<FaceVerifyApiOptions>>().Value;
    http.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
    http.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
    http.DefaultRequestHeaders.UserAgent.ParseAdd("FaceVerify.Client/1.0");
});

// The client only relays uploads to the API. Keep the whole form in memory: with the memory
// threshold equal to the body cap, no biometric upload is ever buffered to a temp file.
const long maxUploadBytes = 25L * 1024 * 1024;
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxUploadBytes;
    options.MemoryBufferThreshold = (int)maxUploadBytes;
    options.ValueLengthLimit = 64 * 1024;
    options.MultipartHeadersLengthLimit = 16 * 1024;
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxUploadBytes);

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Content-Security-Policy"] =
        "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; " +
        "form-action 'self'; frame-ancestors 'none'; base-uri 'self'";

    await next().ConfigureAwait(false);
});

app.UseStaticFiles();
app.UseRouting();
app.MapRazorPages();

app.Run();

/// <summary>Exposed so integration tests can host the client with <c>WebApplicationFactory</c>.</summary>
public partial class Program;
