using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Services.Js;

/// <summary>
/// The chart page's HUD measuring: <c>js/hudLayout.js</c> publishes the
/// sizes of the HUD stacks, the edit bar and the Layers button on the
/// page's <c>.map-container</c>, and app.css lays the overlays out by them. It
/// also tells what part of the chart the HUD leaves free, for a camera fit.
/// The page owns it, not the map engine: the HUD is the page's own markup,
/// the same over either engine, and stays up when an engine fails.
/// <code>
/// _hudLayout = new HudLayout(JS, Logger);
/// _ = _hudLayout.AttachAsync("mapDiv");   // once the page has rendered
/// await controls.FitBoundsAsync(south, west, north, east, await _hudLayout.FreeAreaAsync());
/// await _hudLayout.DisposeAsync();        // when it leaves
/// </code>
/// </summary>
/// <param name="js">Imports the module.</param>
/// <param name="logger">Where a failure is reported; the HUD then keeps
/// its unmeasured layout (app.css's fallbacks), and a fit takes the whole
/// chart.</param>
public sealed class HudLayout(IJSRuntime js, ILogger logger) : IAsyncDisposable
{
    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/hudLayout.js";

    // Set together once the attach has answered (attachment 0: nothing
    // attached), for DisposeAsync.
    private IJSObjectReference? _module;
    private int _attachment;
    private string _mapElementId = "";
    private bool _disposed;

    /// <summary>Starts measuring the page that holds the element
    /// <paramref name="mapElementId"/>. Never throws, so the page need not
    /// wait for it. A page that leaves while the module loads attaches
    /// nothing.</summary>
    public async Task AttachAsync(string mapElementId)
    {
        IJSObjectReference? module = null;
        try
        {
            module = await js.ImportModuleAsync(ModulePath);
            int attachment = _disposed ? 0 : await module.InvokeAsync<int>("observeBottomStack", mapElementId);
            // Left meanwhile: DisposeAsync found nothing to end.
            if (_disposed)
            {
                await EndAsync(module, attachment);
                return;
            }
            _module = module;
            _mapElementId = mapElementId;
            _attachment = attachment;
            if (attachment == 0)
                logger.LogWarning("[map] the HUD layout found no HUD stacks around #{Element}; the HUD keeps its unmeasured layout",
                    mapElementId);
        }
        catch (JSDisconnectedException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            logger.LogHandledError("[map] the HUD layout failed; the HUD keeps its unmeasured layout", ex);
            await EndAsync(module, 0);
        }
    }

    /// <summary>What the HUD covers at the chart's edges as it stands now
    /// (<see cref="FreeArea"/>). Nothing before the attach has answered and
    /// after a failure: a fit then takes the whole chart. Never throws.</summary>
    public async Task<FitInsets> FreeAreaAsync()
    {
        if (_module is not { } module) return default;
        try
        {
            return FreeArea.Find(await module.InvokeAsync<double[]?>("measureOverlays", _mapElementId));
        }
        catch (JSDisconnectedException) { return default; }
        catch (ObjectDisposedException) { return default; }
        catch (Exception ex)
        {
            logger.LogHandledError("[map] the HUD could not be measured; the fit takes the whole chart", ex);
            return default;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        var module = _module;
        _module = null;
        await EndAsync(module, _attachment);
    }

    // Never throws either: the page still has its chart to release.
    private async ValueTask EndAsync(IJSObjectReference? module, int attachment)
    {
        try
        {
            try
            {
                if (attachment != 0) await module.InvokeVoidQuietAsync("detachBottomStack", attachment);
            }
            finally
            {
                await module.DisposeQuietlyAsync();
            }
        }
        catch (JSException ex)
        {
            logger.LogHandledError("[map] ending the HUD layout failed", ex);
        }
    }
}
