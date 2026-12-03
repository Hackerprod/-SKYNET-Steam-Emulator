using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Http.Features;

namespace SKYNET_server.Services.Workshop;

/// <summary>
/// First filter of an admin page (it runs before the antiforgery filter, which reads the form): a request without an admin
/// web session is answered at once and its body is never read, and an admin request gets the body cap of that page.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AdminRequestGateAttribute : Attribute, IAsyncAuthorizationFilter, IOrderedFilter
{
    private readonly long _maxBodyBytes;

    public AdminRequestGateAttribute(long maxBodyBytes) => _maxBodyBytes = maxBodyBytes;

    /// <summary>When set, the multipart form limit of this request (the framework default is 128 MB).</summary>
    public long MaxMultipartBytes { get; set; }

    public int Order => int.MinValue;

    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        var state = http.RequestServices.GetRequiredService<SteamApiStateService>();
        var token = http.Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;
        if (!state.IsWebAdmin(token))
        {
            context.Result = http.Request.Headers["X-Requested-With"] == "XMLHttpRequest"
                ? new JsonResult(new { success = false, message = "Not authorized." }) { StatusCode = StatusCodes.Status401Unauthorized }
                : new RedirectToPageResult("/Auth/Login");
            return Task.CompletedTask;
        }

        var feature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
        {
            feature.MaxRequestBodySize = _maxBodyBytes;
        }

        if (MaxMultipartBytes > 0 && http.Request.HasFormContentType)
        {
            http.Features.Set<IFormFeature>(new FormFeature(http.Request, new Microsoft.AspNetCore.Http.Features.FormOptions
            {
                MultipartBodyLengthLimit = MaxMultipartBytes,
                ValueLengthLimit = 64 * 1024
            }));
        }

        return Task.CompletedTask;
    }
}
