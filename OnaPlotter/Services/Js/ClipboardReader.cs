using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace OnaPlotter.Services.Js;

/// <summary>Pasting into a dialog's fields (<c>platform/clipboard.js</c>). A
/// browser that cannot do it, or a page that is leaving, is not an error: the
/// helm can still type.</summary>
public sealed class ClipboardReader(IJSRuntime js, ILogger<ClipboardReader> logger)
{
    private readonly JsModule _module = new(js, "./js/platform/clipboard.js");

    /// <summary>Whether <see cref="ReadAsync"/> can be offered.</summary>
    public Task<bool> CanReadAsync() => CallAsync<bool>("canReadText");

    /// <summary>The clipboard's text; null when the browser or the helm
    /// refused it. Browsers may ask first, so this can take long.</summary>
    public Task<string?> ReadAsync() => CallAsync<string>("readText");

    /// <summary>Makes a paste replace the field's whole text.</summary>
    public Task ReplaceOnPasteAsync(ElementReference input) => CallAsync<object>("replaceOnPaste", input);

    /// <summary>Focuses <paramref name="input"/> if the focus is still on
    /// <paramref name="button"/> or nowhere.</summary>
    public Task FocusUnlessMovedOnAsync(ElementReference input, ElementReference button) =>
        CallAsync<object>("focusUnlessMovedOn", input, button);

    private async Task<T?> CallAsync<[DynamicallyAccessedMembers(JsAnswer.ResultMembers)] T>(string function, params object?[] args)
    {
        try
        {
            var module = await _module.GetAsync();
            return await module.InvokeAsync<T?>(function, args);
        }
        catch (JSDisconnectedException) { return default; }
        catch (JSException ex)
        {
            logger.LogWarning(ex, "The clipboard could not be used");
            return default;
        }
    }
}
