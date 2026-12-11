using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Models;

namespace FaceVerify.Core.Services;

internal sealed class ImageGuard
{
    private readonly IImageValidator _validator;

    public ImageGuard(IImageValidator validator) => _validator = validator;

    public ImageInfo Validate(ImagePayload image)
    {
        var result = _validator.Validate(image.Bytes, image.ContentType);
        if (result.IsValid && result.Info is not null)
        {
            return result.Info;
        }

        throw result.ErrorCode == ErrorCodes.ImageTooLarge
            ? FaceVerifyException.TooLarge(result.ErrorMessage ?? "Image exceeds the configured size limit.")
            : new FaceVerifyException(ErrorCodes.InvalidImage, result.ErrorMessage ?? "Image is not a supported JPEG, PNG or WebP file.", 415);
    }
}
