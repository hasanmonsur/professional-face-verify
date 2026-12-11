using Microsoft.AspNetCore.Mvc.RazorPages;

namespace FaceVerify.Client.Pages;

public sealed class ErrorModel : PageModel
{
    public string? RequestId { get; private set; }

    public void OnGet(string? requestId) => RequestId = requestId;
}
