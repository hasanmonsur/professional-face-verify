using FaceVerify.Client.Services;
using FaceVerify.TestSupport;
using Microsoft.AspNetCore.Http;

namespace FaceVerify.Client.Tests;

public sealed class UploadsTests
{
    [Theory]
    [InlineData("image/png", "face.png", "image/png")]
    [InlineData("IMAGE/JPEG", "face.jpg", "image/jpeg")]
    [InlineData("", "face.webp", "image/webp")]
    [InlineData("application/octet-stream", "FACE.PNG", "image/png")]
    public void ResolveContentType_NormalizesAllowedTypes(string declared, string name, string expected)
        => Assert.Equal(expected, Uploads.ResolveContentType(declared, name));

    [Theory]
    [InlineData("application/pdf", "face.txt")]
    [InlineData("", "face.gif")]
    [InlineData("", "face")]
    public void ResolveContentType_RejectsUnsupported(string declared, string name)
        => Assert.Null(Uploads.ResolveContentType(declared, name));

    [Fact]
    public async Task ReadAsync_RejectsImagesOutsideSizeBounds()
    {
        var tooSmall = FormFile(new byte[Uploads.MinImageBytes - 1]);
        var tooLarge = FormFile(new byte[Uploads.MaxImageBytes + 1]);

        Assert.Null(await Uploads.ReadAsync(tooSmall, CancellationToken.None));
        Assert.Null(await Uploads.ReadAsync(tooLarge, CancellationToken.None));
    }

    [Fact]
    public async Task ReadAsync_RejectsUnsupportedContent()
    {
        var file = FormFile(TestImages.Png(640, 480), fileName: "face.gif", contentType: "image/gif");

        Assert.Null(await Uploads.ReadAsync(file, CancellationToken.None));
    }

    [Fact]
    public async Task ReadAsync_ReturnsBoundedCopyAndInfersContentType()
    {
        var bytes = TestImages.Png(640, 480);
        var file = FormFile(bytes, fileName: "FACE.PNG", contentType: "application/octet-stream");

        var upload = await Uploads.ReadAsync(file, CancellationToken.None);

        Assert.NotNull(upload);
        Assert.Equal("FACE.PNG", upload.FileName);
        Assert.Equal("image/png", upload.ContentType);
        Assert.Equal(bytes, upload.Content);
    }

    private static FormFile FormFile(
        byte[] content,
        string fileName = "face.png",
        string contentType = "image/png")
        => new FormFile(new MemoryStream(content), 0, content.Length, "image", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
}
