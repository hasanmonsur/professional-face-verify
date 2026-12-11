using FaceVerify.Client.Models;
using FaceVerify.Client.Options;
using FaceVerify.Client.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace FaceVerify.Client.Pages;

public sealed class LivenessModel : PageModel
{
    private readonly FaceVerifyApiClient _api;
    private readonly FaceVerifyApiOptions _options;

    public LivenessModel(FaceVerifyApiClient api, IOptions<FaceVerifyApiOptions> options)
    {
        _api = api;
        _options = options.Value;
    }

    [BindProperty]
    public LivenessForm Form { get; set; } = new();

    public ApiResult<LivenessResponse>? Result { get; private set; }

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
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var upload = Form.Image is null
            ? null
            : await Uploads.ReadAsync(Form.Image, cancellationToken).ConfigureAwait(false);

        if (upload is null)
        {
            ModelState.AddModelError(
                "Form.Image",
                "The image must be a PNG, JPEG, or WebP image between 1 KiB and 4 MiB.");
            return Page();
        }

        Result = await _api.CheckLivenessAsync(
            new LivenessInput(
                upload,
                DevHeadersEnabled ? Form.DevPersona : null,
                DevHeadersEnabled ? VerifyModel.ParseDevLiveness(Form.DevLiveness) : null),
            cancellationToken).ConfigureAwait(false);

        return Page();
    }
}
