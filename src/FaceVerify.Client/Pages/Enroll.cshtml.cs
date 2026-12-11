using FaceVerify.Client.Models;
using FaceVerify.Client.Options;
using FaceVerify.Client.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace FaceVerify.Client.Pages;

public sealed class EnrollModel : PageModel
{
    private readonly FaceVerifyApiClient _api;
    private readonly FaceVerifyApiOptions _options;

    public EnrollModel(FaceVerifyApiClient api, IOptions<FaceVerifyApiOptions> options)
    {
        _api = api;
        _options = options.Value;
    }

    [BindProperty]
    public EnrollForm Form { get; set; } = new();

    public ApiResult<EnrollResponse>? Result { get; private set; }

    public bool DevHeadersEnabled => _options.EnableDevHeaders;

    public void OnGet()
    {
        if (DevHeadersEnabled)
        {
            Form.DevPersona = _options.DefaultDevPersona;
        }
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (Form.Images.Count is < 1 or > Uploads.MaxImagesPerEnrollment)
        {
            ModelState.AddModelError(
                "Form.Images",
                $"Select between 1 and {Uploads.MaxImagesPerEnrollment} images.");
        }

        if (!Form.Consent)
        {
            ModelState.AddModelError("Form.Consent", "Consent must be confirmed before enrolling.");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var uploads = new List<UploadFile>(Form.Images.Count);
        foreach (var image in Form.Images)
        {
            var upload = await Uploads.ReadAsync(image, cancellationToken).ConfigureAwait(false);
            if (upload is null)
            {
                ModelState.AddModelError(
                    "Form.Images",
                    $"'{image.FileName}' must be a PNG, JPEG, or WebP image between 1 KiB and 4 MiB.");
                continue;
            }

            uploads.Add(upload);
        }

        if (uploads.Count != Form.Images.Count)
        {
            return Page();
        }

        Result = await _api.EnrollAsync(
            new EnrollInput(
                Form.ExternalId.Trim(),
                string.IsNullOrWhiteSpace(Form.DisplayName) ? null : Form.DisplayName.Trim(),
                Consent: true,
                Form.ConsentVersion.Trim(),
                Form.Replace,
                uploads,
                DevHeadersEnabled ? Form.DevPersona : null),
            cancellationToken).ConfigureAwait(false);

        return Page();
    }
}
