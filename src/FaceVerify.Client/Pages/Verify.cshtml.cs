using FaceVerify.Client.Models;
using FaceVerify.Client.Options;
using FaceVerify.Client.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace FaceVerify.Client.Pages;

public sealed class VerifyModel : PageModel
{
    private readonly FaceVerifyApiClient _api;
    private readonly FaceVerifyApiOptions _options;

    public VerifyModel(FaceVerifyApiClient api, IOptions<FaceVerifyApiOptions> options)
    {
        _api = api;
        _options = options.Value;
    }

    [BindProperty]
    public VerifyForm Form { get; set; } = new();

    public ApiResult<VerifyResponse>? Result { get; private set; }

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
                "The probe must be a PNG, JPEG, or WebP image between 1 KiB and 4 MiB.");
            return Page();
        }

        Result = await _api.VerifyAsync(
            new VerifyInput(
                Form.ExternalId.Trim(),
                upload,
                Form.Threshold,
                Form.RequireLiveness,
                DevHeadersEnabled ? Form.DevPersona : null,
                DevHeadersEnabled ? ParseDevLiveness(Form.DevLiveness) : null),
            cancellationToken).ConfigureAwait(false);

        return Page();
    }

    internal static bool? ParseDevLiveness(string value) => value switch
    {
        "live" => true,
        "spoof" => false,
        _ => null
    };
}
