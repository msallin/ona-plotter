using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Services.Js;

/// <summary>
/// The chart page's HUD measuring: <c>js/hudLayout.js</c> publishes the
/// sizes of the HUD stacks, the edit bar and the Layers button on the
/// page's <c>.map-container</c>, and app.css lays the overlays out by them. It
/// also tells what part of the chart the HUD leaves free, for a camera fit, and
/// reports where the HUD lies each time that changes, for a chart that follows
/// the boat.
/// The page owns it, not the map engine: the HUD is the page's own markup
/// and stays up when the engine fails.
/// <code>
/// _hudLayout = new HudLayout(JS, Logger, onBoxes: PushHudBoxes, Time);
/// _ = _hudLayout.AttachAsync("mapDiv");   // once the page has rendered
/// var free = await _hudLayout.FreeAreaAsync();
/// _map.Layers.View.FitBounds(south, west, north, east, free);
/// await _hudLayout.DisposeAsync();        // when it leaves
/// </code>
/// </summary>
/// <param name="js">Imports the module.</param>
/// <param name="logger">Where a failure is reported; the HUD then keeps
/// its unmeasured layout (app.css's fallbacks), and a fit takes the whole
/// chart.</param>
/// <param name="onBoxes">Told when <see cref="Boxes"/> changed.</param>
/// <param name="time">Paces the repeats of a failed start of the
/// reports.</param>
public sealed class HudLayout(IJSRuntime js, ILogger logger, Action onBoxes, TimeProvider time) : IAsyncDisposable
{
    /// <summary>How long after the reports failed to start they are asked for
    /// again; twice as long each time, up to <see cref="MaxRetryDelay"/>.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between two tries.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/hudLayout.js";

    // Set together once the attach has answered (attachment 0: nothing
    // attached), for DisposeAsync.
    private IJSObjectReference? _module;
    private int _attachment;
    private string _mapElementId = "";
    private DotNetObjectReference<HudLayout>? _self;
    private bool _disposed;
    private readonly CancellationTokenSource _left = new();

    /// <summary>Where the HUD lies over the chart as last reported, laid out
    /// as <see cref="FreeArea.Find"/> takes it; empty until measured.</summary>
    public double[] Boxes { get; private set; } = [];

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
            if (attachment != 0) await ReportBoxesAsync(module);
            else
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

    // On its own: without the reports the HUD is still laid out. Until they
    // start, a followed boat may lie under a card.
    private async Task ReportBoxesAsync(IJSObjectReference module)
    {
        _self = DotNetObjectReference.Create(this);
        for (var delay = RetryDelay; ; delay = delay * 2 < MaxRetryDelay ? delay * 2 : MaxRetryDelay)
        {
            try
            {
                await module.InvokeVoidAsync("observeOverlays", _mapElementId, _self);
                return;
            }
            catch (JSException ex)
            {
                // Said once, not at every try.
                if (delay == RetryDelay)
                    logger.LogHandledError("[map] the HUD is not reported yet; a followed boat may lie under a card", ex);
            }
            try { await Task.Delay(delay, time, _left.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>The page's boxes changed (<c>observeOverlays</c>).</summary>
    [JSInvokable]
    public void OnOverlays(double[] boxes)
    {
        if (_disposed) return;
        Boxes = boxes;
        onBoxes();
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
        _left.Cancel();
        var module = _module;
        _module = null;
        await EndAsync(module, _attachment);
        _self?.Dispose();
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
