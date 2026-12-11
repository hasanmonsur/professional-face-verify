using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace FaceVerify.LoadTest;

/// <summary>
/// Closed-loop load generator for the FaceVerify API. It pre-builds multipart bodies so
/// the client process measures the server rather than MIME assembly, and it reports
/// throughput and latency percentiles for a fixed-duration run.
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> Main(string[] args)
    {
        var options = LoadOptions.Parse(args);
        if (options.ShowHelp)
        {
            LoadOptions.PrintHelp();
            return 0;
        }

        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = options.Concurrency + 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.None,
            EnableMultipleHttp2Connections = true
        };

        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds)
        };
        http.DefaultRequestHeaders.ExpectContinue = false;

        var apiKey = options.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            var tenant = await CreateTenantAsync(http, options).ConfigureAwait(false);
            apiKey = tenant.ApiKey;
            Console.WriteLine($"Created tenant {tenant.TenantId} with key prefix {tenant.KeyPrefix}.");
        }

        var image = BuildPng(640, 480);
        await EnsureSubjectAsync(http, apiKey, options, image).ConfigureAwait(false);

        var verifyBody = BuildMultipartBody(options, image, includeExternalId: true);
        var livenessBody = BuildMultipartBody(options, image, includeExternalId: false);

        Console.WriteLine(
            $"Target {options.BaseUrl}  mode={options.Mode}  duration={options.DurationSeconds}s  " +
            $"concurrency={options.Concurrency}  persona={options.Persona}");

        await WarmupAsync(http, apiKey, options, verifyBody, livenessBody).ConfigureAwait(false);

        var samples = new ConcurrentBag<double>();
        var statuses = new ConcurrentDictionary<int, long>();
        long requests = 0;
        long failures = 0;
        long verified = 0;
        long notVerified = 0;

        var stopwatch = Stopwatch.StartNew();
        var workers = Enumerable.Range(0, options.Concurrency)
            .Select(worker => RunWorkerAsync(
                worker,
                http,
                apiKey,
                options,
                verifyBody,
                livenessBody,
                samples,
                statuses,
                () => Interlocked.Increment(ref requests),
                () => Interlocked.Increment(ref failures),
                value =>
                {
                    if (value)
                    {
                        Interlocked.Increment(ref verified);
                    }
                    else
                    {
                        Interlocked.Increment(ref notVerified);
                    }
                }))
            .ToArray();

        await Task.WhenAll(workers).ConfigureAwait(false);
        stopwatch.Stop();

        Report(options, stopwatch.Elapsed, requests, failures, verified, notVerified, statuses, samples);
        return failures == 0 ? 0 : 1;
    }

    private static async Task RunWorkerAsync(
        int worker,
        HttpClient http,
        string apiKey,
        LoadOptions options,
        MultipartBody verifyBody,
        MultipartBody livenessBody,
        ConcurrentBag<double> samples,
        ConcurrentDictionary<int, long> statuses,
        Action onRequest,
        Action onFailure,
        Action<bool> onVerification)
    {
        var endAt = Stopwatch.GetTimestamp() + (long)(options.DurationSeconds * Stopwatch.Frequency);
        var random = new Random(unchecked(Environment.TickCount * 31 + worker));

        while (Stopwatch.GetTimestamp() < endAt)
        {
            var useLiveness = options.Mode == "liveness" ||
                (options.Mode == "mixed" && random.NextDouble() < options.LivenessRatio);
            var body = useLiveness ? livenessBody : verifyBody;

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                useLiveness ? "/v1/liveness" : "/v1/verify")
            {
                Content = new ByteArrayContent(body.Bytes)
                {
                    Headers =
                    {
                        ContentType = MediaTypeHeaderValue.Parse(
                            $"multipart/form-data; boundary={body.Boundary}")
                    }
                }
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Add("X-Dev-Face-Key", options.Persona);
            request.Headers.Add("X-Dev-Liveness", random.NextDouble() < options.SpoofRatio ? "false" : "true");

            var started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false);

                var status = (int)response.StatusCode;
                statuses.AddOrUpdate(status, 1, static (_, count) => count + 1);
                samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                onRequest();

                if (status is >= 200 and < 300 && !useLiveness)
                {
                    var payload = await response.Content.ReadFromJsonAsync<VerifyPayload>(Json)
                        .ConfigureAwait(false);
                    onVerification(payload?.Verified == true);
                }
                else
                {
                    await response.Content.CopyToAsync(Stream.Null).ConfigureAwait(false);
                    if (status is < 200 or >= 300)
                    {
                        onFailure();
                    }
                }
            }
            catch
            {
                onFailure();
                samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }
    }

    private static async Task WarmupAsync(
        HttpClient http,
        string apiKey,
        LoadOptions options,
        MultipartBody verifyBody,
        MultipartBody livenessBody)
    {
        Console.Write("Warming up... ");
        var endAt = Stopwatch.GetTimestamp() + (long)(options.WarmupSeconds * Stopwatch.Frequency);
        var tasks = Enumerable.Range(0, Math.Min(32, options.Concurrency)).Select(async worker =>
        {
            while (Stopwatch.GetTimestamp() < endAt)
            {
                var body = options.Mode == "liveness" ? livenessBody : verifyBody;
                using var request = new HttpRequestMessage(
                    HttpMethod.Post,
                    options.Mode == "liveness" ? "/v1/liveness" : "/v1/verify")
                {
                    Content = new ByteArrayContent(body.Bytes)
                    {
                        Headers =
                        {
                            ContentType = MediaTypeHeaderValue.Parse(
                                $"multipart/form-data; boundary={body.Boundary}")
                        }
                    }
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Headers.Add("X-Dev-Face-Key", options.Persona);
                try
                {
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                        .ConfigureAwait(false);
                    await response.Content.CopyToAsync(Stream.Null).ConfigureAwait(false);
                }
                catch
                {
                    // Warmup failures are reported by the measured run.
                }
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        Console.WriteLine("done.");
    }

    private static async Task EnsureSubjectAsync(
        HttpClient http,
        string apiKey,
        LoadOptions options,
        byte[] image)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(options.ExternalId), "externalId");
        form.Add(new StringContent("true"), "consent");
        form.Add(new StringContent("v1"), "consentVersion");
        form.Add(new StringContent("true"), "replace");
        var file = new ByteArrayContent(image);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "image", "face.png");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/subjects") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Add("X-Dev-Face-Key", options.Persona);

        using var response = await http.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Could not enroll the load-test subject ({(int)response.StatusCode}): {body}");
        }

        Console.WriteLine($"Enrolled load-test subject '{options.ExternalId}'.");
    }

    private static async Task<TenantPayload> CreateTenantAsync(HttpClient http, LoadOptions options)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/tenants")
        {
            Content = JsonContent.Create(new { name = $"loadtest-{Guid.NewGuid():N}" })
        };
        request.Headers.Add("X-Admin-Key", options.AdminKey);

        using var response = await http.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Could not create a load-test tenant ({(int)response.StatusCode}): {body}. " +
                "Pass --api-key or a valid --admin-key.");
        }

        return JsonSerializer.Deserialize<TenantPayload>(body, Json)
            ?? throw new InvalidOperationException("Tenant response was empty.");
    }

    private static MultipartBody BuildMultipartBody(LoadOptions options, byte[] image, bool includeExternalId)
    {
        var boundary = "----FaceVerifyLoad" + Guid.NewGuid().ToString("N");
        using var stream = new MemoryStream();

        if (includeExternalId)
        {
            WriteText(stream, $"--{boundary}\r\n");
            WriteText(stream, "Content-Disposition: form-data; name=\"externalId\"\r\n\r\n");
            WriteText(stream, options.ExternalId);
            WriteText(stream, "\r\n");
        }

        WriteText(stream, $"--{boundary}\r\n");
        WriteText(stream, "Content-Disposition: form-data; name=\"image\"; filename=\"face.png\"\r\n");
        WriteText(stream, "Content-Type: image/png\r\n\r\n");
        stream.Write(image);
        WriteText(stream, "\r\n");
        WriteText(stream, $"--{boundary}--\r\n");

        return new MultipartBody(stream.ToArray(), boundary);
    }

    private static void WriteText(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        stream.Write(bytes);
    }

    private static void Report(
        LoadOptions options,
        TimeSpan elapsed,
        long requests,
        long failures,
        long verified,
        long notVerified,
        ConcurrentDictionary<int, long> statuses,
        ConcurrentBag<double> samples)
    {
        var seconds = Math.Max(elapsed.TotalSeconds, 0.001);
        var sorted = samples.ToArray();
        Array.Sort(sorted);

        Console.WriteLine();
        Console.WriteLine("=== FaceVerify load test result ===");
        Console.WriteLine($"Elapsed            : {seconds:0.000}s");
        Console.WriteLine($"Requests           : {requests}");
        Console.WriteLine($"Throughput         : {requests / seconds:0.0} req/s");
        Console.WriteLine($"Failures           : {failures} ({(requests == 0 ? 0 : 100.0 * failures / requests):0.00}%)");
        Console.WriteLine($"Verify matched     : {verified}");
        Console.WriteLine($"Verify not matched : {notVerified}");
        Console.WriteLine("Status codes       : " + string.Join(
            ", ",
            statuses.OrderBy(static pair => pair.Key)
                .Select(static pair => $"{pair.Key}={pair.Value}")));
        Console.WriteLine(
            $"Latency ms         : p50={Percentile(sorted, 50):0.00}  p95={Percentile(sorted, 95):0.00}  " +
            $"p99={Percentile(sorted, 99):0.00}  max={Percentile(sorted, 100):0.00}");

        var target = requests / seconds;
        Console.WriteLine(target >= 1000
            ? "Result             : PASS (>= 1000 req/s on the application tier)"
            : "Result             : BELOW TARGET (< 1000 req/s; increase concurrency or add pods)");
    }

    private static double Percentile(double[] sorted, int percentile)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        var index = (int)Math.Ceiling(sorted.Length * (percentile / 100.0)) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static byte[] BuildPng(int width, int height, int totalBytes = 2048)
    {
        var bytes = new byte[totalBytes];
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(bytes);
        bytes[11] = 13;
        "IHDR"u8.CopyTo(bytes.AsSpan(12));
        WriteBigEndian(bytes, 16, width);
        WriteBigEndian(bytes, 20, height);
        return bytes;
    }

    private static void WriteBigEndian(byte[] target, int offset, int value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }

    private sealed record MultipartBody(byte[] Bytes, string Boundary);
    private sealed record TenantPayload(Guid TenantId, string ApiKey, string KeyPrefix, string[] Scopes);
    private sealed record VerifyPayload(bool Verified, string Reason);
}

public sealed class LoadOptions
{
    public string BaseUrl { get; init; } = "http://127.0.0.1:5080";
    public string AdminKey { get; init; } = "dev-admin-key-change-me";
    public string? ApiKey { get; init; }
    public string ExternalId { get; init; } = "loadtest-user";
    public string Persona { get; init; } = "loadtest-persona";
    public string Mode { get; init; } = "verify";
    public int Concurrency { get; init; } = 200;
    public int DurationSeconds { get; init; } = 15;
    public int WarmupSeconds { get; init; } = 2;
    public int RequestTimeoutSeconds { get; init; } = 30;
    public double SpoofRatio { get; init; }
    public double LivenessRatio { get; init; } = 0.5;
    public bool ShowHelp { get; init; }

    public static LoadOptions Parse(string[] args)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h" or "/?")
            {
                return new LoadOptions { ShowHelp = true };
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var key = arg[2..];
            var value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i]
                : "true";
            values[key] = value;
        }

        return new LoadOptions
        {
            BaseUrl = Get(values, "url", "http://127.0.0.1:5080"),
            AdminKey = Get(values, "admin-key", "dev-admin-key-change-me"),
            ApiKey = GetOptional(values, "api-key", null),
            ExternalId = Get(values, "external-id", "loadtest-user"),
            Persona = Get(values, "persona", "loadtest-persona"),
            Mode = Get(values, "mode", "verify").ToLowerInvariant(),
            Concurrency = GetInt(values, "concurrency", 200),
            DurationSeconds = GetInt(values, "duration", 15),
            WarmupSeconds = GetInt(values, "warmup", 2),
            RequestTimeoutSeconds = GetInt(values, "timeout", 30),
            SpoofRatio = GetDouble(values, "spoof-ratio", 0),
            LivenessRatio = GetDouble(values, "liveness-ratio", 0.5)
        };
    }

    public static void PrintHelp()
    {
        Console.WriteLine(
            """
            FaceVerify load test

            Usage: dotnet run --project tools/FaceVerify.LoadTest -- [options]

              --url <url>              API base url (default http://127.0.0.1:5080)
              --admin-key <key>        Admin key used to create a tenant when --api-key is absent
              --api-key <key>          Existing API key with verify scope
              --external-id <id>       Subject to enroll and verify (default loadtest-user)
              --persona <name>         Dev-only mock face persona (default loadtest-persona)
              --mode <verify|liveness|mixed>   Request mix (default verify)
              --concurrency <n>        Concurrent workers (default 200)
              --duration <seconds>     Measured duration (default 15)
              --warmup <seconds>       Warmup duration (default 2)
              --timeout <seconds>      Per-request timeout (default 30)
              --spoof-ratio <0..1>     Fraction of requests with a spoofed liveness header
              --liveness-ratio <0..1>  Liveness share in mixed mode (default 0.5)
            """);
    }

    private static string Get(Dictionary<string, string?> values, string key, string defaultValue)
        => values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : defaultValue;

    private static string? GetOptional(Dictionary<string, string?> values, string key, string? defaultValue)
        => values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : defaultValue;

    private static int GetInt(Dictionary<string, string?> values, string key, int defaultValue)
        => values.TryGetValue(key, out var value) &&
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : defaultValue;

    private static double GetDouble(Dictionary<string, string?> values, string key, double defaultValue)
        => values.TryGetValue(key, out var value) &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : defaultValue;
}
