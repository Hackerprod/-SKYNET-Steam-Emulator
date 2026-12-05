using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace SKYNET_server.Pages;

/// <summary>How a status message is styled. Decided by the code that sets the message, never by reading its text (the text can be translated).</summary>
public enum StatusKind
{
    Success,
    Error
}

/// <summary>
/// Pages that show a one-off message after a redirect (TempData). The message and its kind travel together, so the toast style does not
/// depend on the wording or the language of the message.
/// </summary>
public abstract class StatusPageModel : PageModel
{
    [TempData]
    public string StatusMessage { get; set; } = string.Empty;

    [TempData]
    public bool StatusIsError { get; set; }

    public StatusKind StatusKind => StatusIsError ? StatusKind.Error : StatusKind.Success;

    protected void SetStatus(string message, StatusKind kind)
    {
        StatusMessage = message;
        StatusIsError = kind == StatusKind.Error;
    }

    protected void SetStatus(string message, bool success) => SetStatus(message, success ? StatusKind.Success : StatusKind.Error);
}
