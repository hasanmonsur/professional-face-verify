using System.Buffers.Binary;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;

namespace FaceVerify.Infrastructure.Images;

/// <summary>
/// Header-only image validation. No pixel decoding happens in the API tier, so a
/// decompression bomb cannot allocate memory here; dimensions are checked against a
/// hard pixel budget before bytes are ever handed to the engine.
/// </summary>
public sealed class MagicByteImageValidator : IImageValidator
{
    private readonly ImageOptions _options;

    public MagicByteImageValidator(ImageOptions options) => _options = options;

    public ImageValidationResult Validate(ReadOnlySpan<byte> bytes, string? declaredContentType)
    {
        if (bytes.Length < _options.MinBytes)
        {
            return ImageValidationResult.Fail(ErrorCodes.InvalidImage, "Image is empty or too small.");
        }

        if (bytes.Length > _options.MaxBytes)
        {
            return ImageValidationResult.Fail(
                ErrorCodes.ImageTooLarge,
                $"Image exceeds the {_options.MaxBytes} byte limit.");
        }

        ImageInfo? info;
        if (IsJpeg(bytes))
        {
            info = TryReadJpeg(bytes);
        }
        else if (IsPng(bytes))
        {
            info = TryReadPng(bytes);
        }
        else if (IsWebP(bytes))
        {
            info = TryReadWebP(bytes);
        }
        else
        {
            return ImageValidationResult.Fail(ErrorCodes.InvalidImage, "Only JPEG, PNG and WebP images are accepted.");
        }

        if (info is null)
        {
            return ImageValidationResult.Fail(ErrorCodes.InvalidImage, "Image header is malformed.");
        }

        if (!DeclaredTypeMatches(declaredContentType, info.Format))
        {
            return ImageValidationResult.Fail(
                ErrorCodes.InvalidImage,
                "Declared content type does not match the image bytes.");
        }

        if (info.Width <= 0 || info.Height <= 0 ||
            info.Width > _options.MaxWidth || info.Height > _options.MaxHeight ||
            (long)info.Width * info.Height > _options.MaxPixels)
        {
            return ImageValidationResult.Fail(
                ErrorCodes.InvalidImage,
                $"Image dimensions must be between 1 and {_options.MaxWidth}x{_options.MaxHeight} and at most {_options.MaxPixels} pixels.");
        }

        return ImageValidationResult.Ok(info with { SizeBytes = bytes.Length });
    }

    private static bool IsJpeg(ReadOnlySpan<byte> b) =>
        b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    private static bool IsPng(ReadOnlySpan<byte> b) =>
        b.Length >= 24 &&
        b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
        b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;

    private static bool IsWebP(ReadOnlySpan<byte> b) =>
        b.Length >= 30 &&
        b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F' &&
        b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P';

    private static ImageInfo? TryReadJpeg(ReadOnlySpan<byte> b)
    {
        var i = 2;
        while (i + 1 < b.Length)
        {
            if (b[i] != 0xFF)
            {
                i++;
                continue;
            }

            while (i < b.Length && b[i] == 0xFF)
            {
                i++;
            }

            if (i >= b.Length)
            {
                break;
            }

            var marker = b[i++];
            if (marker is 0xD8 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (marker is 0xD9 or 0xDA)
            {
                break;
            }

            if (i + 1 >= b.Length)
            {
                break;
            }

            var segmentLength = (b[i] << 8) | b[i + 1];
            if (segmentLength < 2 || i + segmentLength > b.Length)
            {
                break;
            }

            var isStartOfFrame =
                (marker >= 0xC0 && marker <= 0xC3) ||
                (marker >= 0xC5 && marker <= 0xC7) ||
                (marker >= 0xC9 && marker <= 0xCB) ||
                (marker >= 0xCD && marker <= 0xCF);

            if (isStartOfFrame && segmentLength >= 7)
            {
                var height = (b[i + 3] << 8) | b[i + 4];
                var width = (b[i + 5] << 8) | b[i + 6];
                return new ImageInfo(FaceImageFormat.Jpeg, width, height, b.Length);
            }

            i += segmentLength;
        }

        return null;
    }

    private static ImageInfo? TryReadPng(ReadOnlySpan<byte> b)
    {
        if (b.Length < 24 || b[12] != (byte)'I' || b[13] != (byte)'H' || b[14] != (byte)'D' || b[15] != (byte)'R')
        {
            return null;
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(b.Slice(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(b.Slice(20, 4));
        return new ImageInfo(FaceImageFormat.Png, width, height, b.Length);
    }

    private static ImageInfo? TryReadWebP(ReadOnlySpan<byte> b)
    {
        var chunk = b.Slice(12, 4);
        if (chunk.SequenceEqual("VP8X"u8))
        {
            var width = 1 + (b[24] | (b[25] << 8) | (b[26] << 16));
            var height = 1 + (b[27] | (b[28] << 8) | (b[29] << 16));
            return new ImageInfo(FaceImageFormat.WebP, width, height, b.Length);
        }

        if (chunk.SequenceEqual("VP8 "u8))
        {
            if (b[23] != 0x9D || b[24] != 0x01 || b[25] != 0x2A)
            {
                return null;
            }

            var width = (b[26] | (b[27] << 8)) & 0x3FFF;
            var height = (b[28] | (b[29] << 8)) & 0x3FFF;
            return new ImageInfo(FaceImageFormat.WebP, width, height, b.Length);
        }

        if (chunk.SequenceEqual("VP8L"u8))
        {
            if (b[20] != 0x2F)
            {
                return null;
            }

            var bits = b[21] | (b[22] << 8) | (b[23] << 16) | (b[24] << 24);
            var width = (bits & 0x3FFF) + 1;
            var height = ((bits >> 14) & 0x3FFF) + 1;
            return new ImageInfo(FaceImageFormat.WebP, width, height, b.Length);
        }

        return null;
    }

    private static bool DeclaredTypeMatches(string? declared, FaceImageFormat actual)
    {
        if (string.IsNullOrWhiteSpace(declared))
        {
            return true;
        }

        var mediaType = declared.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (mediaType is "application/octet-stream" or "binary/octet-stream")
        {
            return true;
        }

        var expected = mediaType switch
        {
            "image/jpeg" or "image/jpg" or "image/pjpeg" => FaceImageFormat.Jpeg,
            "image/png" => FaceImageFormat.Png,
            "image/webp" => FaceImageFormat.WebP,
            _ => FaceImageFormat.Unknown
        };

        return expected != FaceImageFormat.Unknown && expected == actual;
    }
}
