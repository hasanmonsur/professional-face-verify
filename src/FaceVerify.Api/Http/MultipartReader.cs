using System.Security.Cryptography;
using System.Text;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using AspNetMultipartReader = Microsoft.AspNetCore.WebUtilities.MultipartReader;

namespace FaceVerify.Api.Http;

public sealed record UploadedImage(byte[] Bytes, string ContentType);

public sealed class ParsedMultipart : IAsyncDisposable
{
    public required IFormCollection Form { get; init; }
    public required IReadOnlyList<UploadedImage> Images { get; init; }

    public ValueTask DisposeAsync()
    {
        foreach (var image in Images)
        {
            CryptographicOperations.ZeroMemory(image.Bytes);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Streaming multipart parser. Unlike <c>HttpRequest.ReadFormAsync</c>, it never lets the
/// framework spool uploaded files to a disk-backed temp file: each section is read directly
/// into a bounded managed buffer, and partial buffers are zeroed on failure. This keeps the
/// "no biometric images at rest" property true even for oversized/malicious uploads.
/// </summary>
public static class MultipartReader
{
    private const int SliceSize = 64 * 1024;
    private const int ValueLengthLimit = 64 * 1024;
    private const int HeadersLengthLimit = 16 * 1024;
    private const int HeadersCountLimit = 32;
    private const int BodyOverheadBytes = 1024 * 1024;

    public static async Task<ParsedMultipart> ReadAsync(
        HttpRequest request,
        string fileField,
        int minCount,
        int maxCount,
        ImageOptions options,
        CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
        {
            throw new FaceVerifyException(
                ErrorCodes.InvalidRequest,
                "Content-Type must be multipart/form-data.",
                415);
        }

        if (!TryGetBoundary(request.ContentType, out var boundary))
        {
            throw new FaceVerifyException(
                ErrorCodes.InvalidRequest,
                "Content-Type must be multipart/form-data with a valid boundary.",
                415);
        }

        var bodyLimit = (long)options.MaxBytes * Math.Max(1, maxCount) + BodyOverheadBytes;
        var reader = new AspNetMultipartReader(boundary, request.Body)
        {
            BodyLengthLimit = bodyLimit,
            HeadersLengthLimit = HeadersLengthLimit,
            HeadersCountLimit = HeadersCountLimit
        };

        var form = new Dictionary<string, StringValues>(StringComparer.Ordinal);
        var images = new List<UploadedImage>(Math.Min(maxCount, 8));

        try
        {
            while (await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false) is { } section)
            {
                if (string.IsNullOrEmpty(section.ContentDisposition) ||
                    !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                    !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
                {
                    throw FaceVerifyException.Invalid(
                        ErrorCodes.InvalidRequest,
                        "Multipart section is malformed.");
                }

                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                if (string.IsNullOrEmpty(name))
                {
                    throw FaceVerifyException.Invalid(
                        ErrorCodes.InvalidRequest,
                        "Multipart section is missing a field name.");
                }

                if (string.Equals(name, fileField, StringComparison.Ordinal))
                {
                    if (images.Count >= maxCount)
                    {
                        throw FaceVerifyException.Invalid(
                            ErrorCodes.InvalidRequest,
                            $"'{fileField}' must contain between {minCount} and {maxCount} file(s).");
                    }

                    var bytes = await ReadBytesLimitedAsync(
                        section.Body,
                        options.MaxBytes,
                        tooLarge: true,
                        cancellationToken).ConfigureAwait(false);

                    if (bytes.Length < options.MinBytes)
                    {
                        CryptographicOperations.ZeroMemory(bytes);
                        throw new FaceVerifyException(
                            ErrorCodes.InvalidImage,
                            "Image is empty or too small.",
                            415);
                    }

                    images.Add(new UploadedImage(
                        bytes,
                        string.IsNullOrWhiteSpace(section.ContentType)
                            ? "application/octet-stream"
                            : section.ContentType));
                }
                else
                {
                    if (disposition.FileName.HasValue && !StringSegment.IsNullOrEmpty(disposition.FileName))
                    {
                        throw FaceVerifyException.Invalid(
                            ErrorCodes.InvalidRequest,
                            $"Unexpected file field '{name}'.");
                    }

                    var value = await ReadStringLimitedAsync(section.Body, cancellationToken).ConfigureAwait(false);
                    form[name] = form.TryGetValue(name, out var existing)
                        ? StringValues.Concat(existing, value)
                        : new StringValues(value);
                }
            }
        }
        catch (InvalidDataException ex)
        {
            ZeroImages(images);
            throw new FaceVerifyException(
                ErrorCodes.InvalidRequest,
                "Multipart body is malformed or too large.",
                400,
                ex);
        }
        catch (IOException ex)
        {
            // A truncated body or a boundary mismatch surfaces as an end-of-stream
            // IOException rather than InvalidDataException. That is a client error.
            ZeroImages(images);
            throw new FaceVerifyException(
                ErrorCodes.InvalidRequest,
                "Multipart body ended unexpectedly.",
                400,
                ex);
        }
        catch
        {
            ZeroImages(images);
            throw;
        }

        if (images.Count < minCount)
        {
            ZeroImages(images);
            throw FaceVerifyException.Invalid(
                ErrorCodes.InvalidRequest,
                $"'{fileField}' must contain between {minCount} and {maxCount} file(s).");
        }

        return new ParsedMultipart { Form = new FormCollection(form), Images = images };
    }

    private static bool TryGetBoundary(string? contentType, out string boundary)
    {
        boundary = string.Empty;
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            !mediaType.Boundary.HasValue)
        {
            return false;
        }

        var value = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        boundary = value;
        return true;
    }

    private static async Task<byte[]> ReadBytesLimitedAsync(
        Stream stream,
        int limit,
        bool tooLarge,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(Math.Min(limit, SliceSize));
        var chunk = new byte[SliceSize];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    throw tooLarge
                        ? FaceVerifyException.TooLarge($"Each image must be at most {limit} bytes.")
                        : FaceVerifyException.Invalid(
                            ErrorCodes.InvalidRequest,
                            $"A form field exceeds the {limit}-byte limit.");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        finally
        {
            if (buffer.TryGetBuffer(out var segment))
            {
                CryptographicOperations.ZeroMemory(segment.AsSpan(0, (int)buffer.Length));
            }

            CryptographicOperations.ZeroMemory(chunk);
        }
    }

    private static async Task<string> ReadStringLimitedAsync(Stream stream, CancellationToken cancellationToken)
    {
        var bytes = await ReadBytesLimitedAsync(
            stream,
            ValueLengthLimit,
            tooLarge: false,
            cancellationToken).ConfigureAwait(false);

        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void ZeroImages(List<UploadedImage> images)
    {
        foreach (var image in images)
        {
            CryptographicOperations.ZeroMemory(image.Bytes);
        }
    }

    public static string? RequiredString(IFormCollection form, string name, int maxLength = 512)
    {
        var value = form[name].ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= maxLength ? value.Trim() : null;
    }

    /// <summary>
    /// Reads an optional text field, returning null when blank and truncating values that
    /// exceed the metadata limit instead of silently dropping them.
    /// </summary>
    public static string? OptionalString(IFormCollection form, string name, int maxLength = 512)
    {
        var value = form[name].ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    public static bool Bool(IFormCollection form, string name, bool defaultValue)
        => bool.TryParse(form[name].ToString(), out var value) ? value : defaultValue;

    public static float? NullableFloat(IFormCollection form, string name)
        => float.TryParse(
            form[name].ToString(),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
}

public sealed record DevFlags(string? Persona, bool? Liveness, int? FaceCount)
{
    public static DevFlags Read(HttpContext context, IHostEnvironment environment)
    {
        if (!environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
        {
            return new DevFlags(null, null, null);
        }

        var persona = context.Request.Headers["X-Dev-Face-Key"].ToString();
        if (string.IsNullOrWhiteSpace(persona) || persona.Length > 128)
        {
            persona = null;
        }

        bool? liveness = bool.TryParse(context.Request.Headers["X-Dev-Liveness"].ToString(), out var live)
            ? live
            : null;

        int? faces = int.TryParse(context.Request.Headers["X-Dev-Faces"].ToString(), out var count) &&
            count is >= 0 and <= 8
            ? count
            : null;

        return new DevFlags(persona, liveness, faces);
    }
}
