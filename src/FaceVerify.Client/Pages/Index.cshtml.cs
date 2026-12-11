using FaceVerify.Client.Models;
using FaceVerify.Client.Options;
using FaceVerify.Client.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace FaceVerify.Client.Pages;

public sealed class IndexModel : PageModel
{
    private readonly FaceVerifyApiClient _api;

    public IndexModel(FaceVerifyApiClient api, IOptions<FaceVerifyApiOptions> options)
    {
        _api = api;
        Options = options.Value;
    }

    public FaceVerifyApiOptions Options { get; }

    public ApiResult<HealthResponse>? Health { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        if (Options.IsConfigured)
        {
            Health = await _api.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
