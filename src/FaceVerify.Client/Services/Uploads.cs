using FaceVerify.Client.Models;

namespace FaceVerify.Client.Services;

/// <summary>
/// Reads an uploaded file into a bounded in-memory buffer. The client never persists biometric
/// images: the Razor Pages form reader is configured with a memory threshold equal to the body
/// cap, and the buffer is handed to <see cref="FaceVerifyApiClient"/> and released with the request.
/// </summary>
public static class Uploads
{
    public const int MaxImageBytes = 4 * 1024 * 1024;
    public const int MinImageBytes = 1024;
    public const int MaxImagesPerEnrollment = 5;

    public static readonly string[] AllowedContentTypes =
        ["image/png", "image/jpeg", "image/webp"];

    public static async Task<UploadFile?> ReadAsync(IFormFile file, CancellationToken cancellationToken)
    {
        if (file.Length < MinImageBytes || file.Length > MaxImageBytes)
        {
            return null;
        }

        var contentType = ResolveContentType(file.ContentType, file.FileName);
        if (contentType is null)
        {
            return null;
        }

        using var buffer = new MemoryStream((int)file.Length);
        await using var stream = file.OpenReadStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

        var name = string.IsNullOrWhiteSpace(file.FileName) ? "face.png" : file.FileName;
        return new UploadFile(name, contentType, buffer.ToArray());
    }

    public static string? ResolveContentType(string? declared, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(declared) &&
            AllowedContentTypes.Contains(declared, StringComparer.OrdinalIgnoreCase))
        {
            return declared.ToLowerInvariant();
        }

        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => null
        };
    }
}
