using Microsoft.JSInterop;
using OnaPlotter.Engine.Radar;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// Production <see cref="IRadarOverlayHost"/> implementation. Wraps
/// the loaded radar JS module (<c>radarLayer.js</c> via the page's
/// imported leaflet interop module). The page calls
/// <see cref="SetModule"/> after the module promise resolves; until
/// then every call no-ops (start reports false), which matches the
/// natural lifecycle (no module loaded yet -> nothing to drive).
/// <para>Hands the JS layer a <see cref="DotNetObjectReference{T}"/> to
/// itself with every start so the overlay can report its spoke-stream
/// state back through <see cref="OnSpokeStreamState"/>.</para>
/// </summary>
public sealed class JsRadarOverlayHost : IRadarOverlayHost, IDisposable
{
    private IJSObjectReference? _module;
    private DotNetObjectReference<JsRadarOverlayHost>? _selfRef;

    public event Action<string, string>? SpokeStreamStateChanged;

    /// <summary>Leaflet draws the radar overlay.</summary>
    public string? Unavailable => null;

    /// <summary>Page-side wiring step: hand over the loaded module
    /// reference once it's available. Subsequent calls overwrite,
    /// which matches the page disposal / re-creation lifecycle on
    /// nav.</summary>
    public void SetModule(IJSObjectReference module) => _module = module;

    public async Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
    {
        if (_module is null) return false;
        try
        {
            // The JS module expects a camelCase object literal. Pass an
            // anonymous shape so the record needs no naming attributes.
            // JS ignores keys it doesn't read yet.
            return await _module.InvokeAsync<bool>("startRadarOverlay", ct, new
            {
                radarId = cfg.RadarId,
                spokeDataUrl = cfg.SpokeDataUrl,
                spokesPerRevolution = cfg.SpokesPerRevolution,
                maxSpokeLength = cfg.MaxSpokeLength,
                range = cfg.Range,
                legend = cfg.Legend,
                opacity = cfg.Opacity,
                useWireBearing = cfg.UseWireBearing,
                hasSparseSpokes = cfg.HasSparseSpokes,
                clutterFilter = cfg.ClutterFilter,
                host = _selfRef ??= DotNetObjectReference.Create(this),
            });
        }
        // Page navigating away mid-call, or a module the page already
        // disposed: nothing was opened.
        catch (JSDisconnectedException) { return false; }
        catch (ObjectDisposedException) { return false; }
        catch (JSException ex)
        {
            throw new RadarOverlayException(ex.Message, ex);
        }
    }

    public async Task StopOverlayAsync(string radarId, CancellationToken ct = default)
    {
        if (_module is null) return;
        try { await _module.InvokeVoidAsync("stopRadarOverlay", ct, radarId); }
        catch (JSDisconnectedException) { }
        catch (ObjectDisposedException) { }
        catch (JSException) { /* teardown should not block */ }
    }

    public async Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default)
    {
        if (_module is null) return false;
        try
        {
            await _module.InvokeVoidAsync("updateRadarRange", ct, radarId, range);
            return true;
        }
        catch (JSDisconnectedException) { return false; }
        catch (ObjectDisposedException) { return false; }
        // JS gone or threw: the manager pushes again on its next pass.
        catch (JSException) { return false; }
    }

    /// <summary>Called by <c>radarSpokeSocket.js</c> when an overlay's spoke
    /// stream changes state (see <see cref="SpokeStreamState"/>).</summary>
    [JSInvokable]
    public void OnSpokeStreamState(string radarId, string state) =>
        SpokeStreamStateChanged?.Invoke(radarId, state);

    public void Dispose()
    {
        _selfRef?.Dispose();
        _selfRef = null;
    }
}
