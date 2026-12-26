using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services;

/// <summary>
/// Routes a text payload through the platform's share or clipboard
/// surface and surfaces a toast for the helm.
///
/// <para>Every "Share" goes through here: waypoints, notes and MOB markers
/// (GeoJSON Feature payloads) and trip summaries (plain text). Each
/// caller builds its text; <c>shareOrCopy</c> of
/// <c>fileTransfer.js</c> does the rest.</para>
///
/// <para>The module is loaded as soon as a page asks for the service: a
/// browser lets the page share or copy only while it handles the tap, and
/// WebKit ends that for a tap that first has to wait for a module.</para>
/// </summary>
public sealed class ShareService
{
    private readonly IJSRuntime _js;
    private readonly IToastService _toasts;

    private Task<IJSObjectReference> _module;
    private bool _isSharing;

    public ShareService(IJSRuntime js, IToastService toasts)
    {
        _js = js ?? throw new ArgumentNullException(nameof(js));
        _toasts = toasts ?? throw new ArgumentNullException(nameof(toasts));
        _module = ImportAsync();
    }

    // A failure stays in the task until a share asks for it.
    private Task<IJSObjectReference> ImportAsync() => _js.ImportModuleAsync("./js/platform/fileTransfer.js");

    /// <summary>Hand <paramref name="text"/> to the platform's
    /// share-sheet (iPad / Android Chrome) or copy it to the
    /// clipboard (desktop). Toasts the outcome. A call while another is
    /// under way, as from a double tap, only says so: the browser would
    /// refuse a second share sheet and copy instead.</summary>
    /// <param name="title">Title shown in the system share sheet
    /// (e.g. waypoint name, "MOB", "Note", trip name).</param>
    /// <param name="text">Payload to share - a pre-serialised
    /// GeoJSON Feature for resource shares, a human-readable
    /// multi-line summary for trip shares.</param>
    /// <param name="errorContext">Label used when an unexpected
    /// JS exception leaks; lets log readers separate
    /// MOB-share failures from waypoint-share failures.</param>
    public async Task ShareTextAsync(string title, string text, string errorContext = "Share")
    {
        if (_isSharing)
        {
            _toasts.Info("Still sharing");
            return;
        }
        _isSharing = true;
        try
        {
            if (_module.IsFaulted || _module.IsCanceled) _module = ImportAsync();
            // Loaded already, so the call below is still within the tap.
            var fileTransfer = await _module;
            string outcome = await fileTransfer.InvokeAsync<string>("shareOrCopy", title, text);
            switch (outcome)
            {
                case "shared":    _toasts.Success("Shared"); break;
                case "copied":    _toasts.Success("Copied to clipboard"); break;
                case "cancelled": /* helm tapped cancel - silent */ break;
                default:          _toasts.Error("Couldn't share or copy."); break;
            }
        }
        catch (JSDisconnectedException) { /* page navigating; silent */ }
        catch (OperationCanceledException) { /* given up on; silent */ }
        catch (JSException ex) { _toasts.LogException(ex, errorContext); }
        finally { _isSharing = false; }
    }
}
