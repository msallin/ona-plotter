using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace OnaPlotter.Services.Js;

/// <summary>Pasting into a dialog's fields (<c>platform/clipboard.js</c>). A
/// browser that cannot do it, or a page that is leaving, is not an error: the
/// helm can still type.</summary>
public sealed class ClipboardReader(IJSRuntime js, ILogger<ClipboardReader> logger)
{
    private IJSObjectReference? _module;

    /// <summary>Whether <see cref="ReadAsync"/> can be offered.</summary>
    public Task<bool> CanReadAsync() => CallAsync<bool>("canReadText");

    /// <summary>The clipboard's text; null when the browser or the helm
    /// refused it. Browsers may ask first, so this can take long.</summary>
    public Task<string?> ReadAsync() => CallAsync<string>("readText");

    /// <summary>Makes a paste replace the field's whole text.</summary>
    public async Task ReplaceOnPasteAsync(ElementReference input)
    {
        if (await ModuleAsync() is { } module) await module.InvokeVoidQuietAsync("replaceOnPaste", input);
    }

    /// <summary>Focuses <paramref name="input"/> if the focus is still on
    /// <paramref name="button"/> or nowhere.</summary>
    public async Task FocusUnlessMovedOnAsync(ElementReference input, ElementReference button)
    {
        if (await ModuleAsync() is { } module) await module.InvokeVoidQuietAsync("focusUnlessMovedOn", input, button);
    }

    private async Task<T?> CallAsync<[DynamicallyAccessedMembers(JsAnswer.ResultMembers)] T>(string function)
    {
        try
        {
            return await ModuleAsync() is { } module ? await module.InvokeAsync<T?>(function) : default;
        }
        catch (JSDisconnectedException) { return default; }
        catch (JSException ex)
        {
            logger.LogWarning(ex, "The clipboard could not be used");
            return default;
        }
    }

    private async Task<IJSObjectReference?> ModuleAsync()
    {
        if (_module is not null) return _module;
        try { return _module = await js.ImportModuleAsync("./js/platform/clipboard.js"); }
        catch (JSDisconnectedException) { return null; }
        catch (JSException ex)
        {
            logger.LogWarning(ex, "The clipboard module could not be loaded");
            return null;
        }
    }
}
