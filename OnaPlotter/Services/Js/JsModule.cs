using Microsoft.JSInterop;

namespace OnaPlotter.Services.Js;

/// <summary>
/// One JavaScript module for one owner: imported when first asked for, shared
/// by all who ask, and released by <see cref="DisposeAsync"/>. A failed import
/// reaches the callers, who report it in their own words; the next call asks
/// again (<see cref="ModuleImports"/>).
/// <code>
/// _script = new JsModule(JS, "./js/searchBoxJs.js");
/// var module = await _script.GetAsync();
/// await module.InvokeVoidAsync("setValue", input, "");
/// await _script.DisposeAsync();
/// </code>
/// </summary>
/// <param name="js">Imports the module.</param>
/// <param name="path">Module path below the app base.</param>
public sealed class JsModule(IJSRuntime js, string path) : IAsyncDisposable
{
    private Task<IJSObjectReference>? _import;
    private bool _disposed;

    /// <summary>The module if it is loaded; null before and after.</summary>
    public IJSObjectReference? Loaded => _import is { IsCompletedSuccessfully: true } import ? import.Result : null;

    /// <summary>The module, imported on first use. Completes at once when it is
    /// loaded, so a call that needs the helm's tap stays within it.</summary>
    /// <param name="ct">Ends this caller's wait, not the import others wait
    /// for.</param>
    /// <exception cref="ObjectDisposedException">The owner let the module go,
    /// also while it was loading.</exception>
    public async Task<IJSObjectReference> GetAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_import is null or { IsFaulted: true } or { IsCanceled: true })
            _import = js.ImportModuleAsync(path);
        var module = await _import.WaitAsync(ct);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return module;
    }

    /// <summary>Does not wait for an import that is still out: that module is
    /// released when it arrives.</summary>
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_import is not { } import) return default;
        _import = null;
        var release = ReleaseAsync(import);
        return import.IsCompleted ? new ValueTask(release) : default;
    }

    private static async Task ReleaseAsync(Task<IJSObjectReference> import)
    {
        IJSObjectReference module;
        try { module = await import; }
        // Nothing to release; whoever asked for the module was told.
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException) { return; }
        await module.DisposeQuietlyAsync();
    }
}
