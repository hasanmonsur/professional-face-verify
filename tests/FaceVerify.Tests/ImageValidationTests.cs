using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using FaceVerify.Infrastructure.Images;
using FaceVerify.TestSupport;

namespace FaceVerify.Tests;

public sealed class ImageValidationTests
{
    private static readonly ImageOptions Options = new()
    {
        MinBytes = 1024,
        MaxBytes = 4 * 1024 * 1024,
        MaxWidth = 8192,
        MaxHeight = 8192,
        MaxPixels = 16_000_000
    };

    [Fact]
    public void AcceptsPngAndReadsDimensions()
    {
        var result = new MagicByteImageValidator(Options).Validate(TestImages.Png(640, 480), "image/png");

        Assert.True(result.IsValid);
        Assert.NotNull(result.Info);
        Assert.Equal(FaceImageFormat.Png, result.Info!.Format);
        Assert.Equal(640, result.Info.Width);
        Assert.Equal(480, result.Info.Height);
    }

    [Fact]
    public void AcceptsJpegAndReadsDimensions()
    {
        var result = new MagicByteImageValidator(Options).Validate(TestImages.Jpeg(1280, 720), "image/jpeg");

        Assert.True(result.IsValid);
        Assert.Equal(FaceImageFormat.Jpeg, result.Info!.Format);
        Assert.Equal(1280, result.Info.Width);
        Assert.Equal(720, result.Info.Height);
    }

    [Fact]
    public void RejectsContentTypeMismatch()
    {
        var result = new MagicByteImageValidator(Options).Validate(TestImages.Png(640, 480), "image/jpeg");

        Assert.False(result.IsValid);
        Assert.Equal(ErrorCodes.InvalidImage, result.ErrorCode);
    }

    [Fact]
    public void AcceptsOctetStream()
    {
        var result = new MagicByteImageValidator(Options).Validate(
            TestImages.Png(640, 480),
            "application/octet-stream");

        Assert.True(result.IsValid);
    }

    [Fact]
    public void RejectsUnknownFormat()
    {
        var bytes = new byte[2048];
        bytes[0] = 0x42;

        var result = new MagicByteImageValidator(Options).Validate(bytes, "image/png");

        Assert.False(result.IsValid);
        Assert.Equal(ErrorCodes.InvalidImage, result.ErrorCode);
    }

    [Fact]
    public void RejectsTooSmallPayload()
    {
        var result = new MagicByteImageValidator(Options).Validate(TestImages.Png(64, 64, totalBytes: 100), "image/png");

        Assert.False(result.IsValid);
        Assert.Equal(ErrorCodes.InvalidImage, result.ErrorCode);
    }

    [Fact]
    public void RejectsOversizedPayload()
    {
        var small = new ImageOptions { MinBytes = 1, MaxBytes = 512 };
        var result = new MagicByteImageValidator(small).Validate(TestImages.Png(640, 480), "image/png");

        Assert.False(result.IsValid);
        Assert.Equal(ErrorCodes.ImageTooLarge, result.ErrorCode);
    }

    [Fact]
    public void RejectsPixelBomb()
    {
        var result = new MagicByteImageValidator(Options).Validate(TestImages.Png(9000, 9000), "image/png");

        Assert.False(result.IsValid);
        Assert.Equal(ErrorCodes.InvalidImage, result.ErrorCode);
    }

    [Fact]
    public void RejectsZeroDimensions()
    {
        var result = new MagicByteImageValidator(Options).Validate(TestImages.Png(0, 480), "image/png");

        Assert.False(result.IsValid);
    }
}
