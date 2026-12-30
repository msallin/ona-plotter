using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace OnaPlotter.Components.Map.Layers;

/// <summary>A boat's row that focuses it, by a tap or, as a role="button"
/// element must, by Enter or Space. Without a context, as for a buddy out of
/// range, there is nothing to focus.</summary>
internal static class FocusRow
{
    public static Task Tap(EventCallback<string> focus, string? context) =>
        context is null ? Task.CompletedTask : focus.InvokeAsync(context);

    public static Task Key(KeyboardEventArgs e, EventCallback<string> focus, string? context) =>
        e.Key is "Enter" or " " ? Tap(focus, context) : Task.CompletedTask;
}
