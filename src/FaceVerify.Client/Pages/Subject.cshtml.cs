using FaceVerify.Client.Models;
using FaceVerify.Client.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace FaceVerify.Client.Pages;

public sealed class SubjectModel : PageModel
{
    private readonly FaceVerifyApiClient _api;

    public SubjectModel(FaceVerifyApiClient api) => _api = api;

    [BindProperty]
    public SubjectForm Form { get; set; } = new();

    public ApiResult<SubjectResponse>? Lookup { get; private set; }

    public string? DeletedId { get; private set; }

    public void OnGet(string? deleted) => DeletedId = deleted;

    public async Task<IActionResult> OnPostLookupAsync(CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        Lookup = await _api.GetSubjectAsync(Form.ExternalId.Trim(), cancellationToken)
            .ConfigureAwait(false);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var externalId = Form.ExternalId.Trim();
        var deleted = await _api.DeleteSubjectAsync(externalId, cancellationToken)
            .ConfigureAwait(false);

        if (!deleted.Success)
        {
            Lookup = ApiResults.Fail<SubjectResponse>(deleted.Error!, deleted.StatusCode);
            return Page();
        }

        return RedirectToPage(new { deleted = externalId });
    }
}
