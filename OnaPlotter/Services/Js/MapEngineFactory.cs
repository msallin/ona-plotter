using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Services.Js;

/// <summary>
/// Creates the chart engine of the Map page (<see cref="CreateAsync"/>)
/// and of the History page (<see cref="CreateHistoryMapAsync"/>), and
/// publishes the Map page's to <see cref="IMapSurfacesHolder"/> when the
/// page asks (<see cref="Publish"/>).
/// <para>The renderer and its WebGL2 context are made here, within
/// <see cref="GlLoadTimeout"/>. A failure or a hang is logged and never
/// thrown: the map is then created without a renderer, so every surface takes
/// the page's calls, nothing is drawn, and starting it raises
/// <see cref="IMapEngineHealth.Failed"/>, on which the page says that the
/// chart is unavailable.</para>
/// </summary>
public sealed class MapEngineFactory
{
    /// <summary>Longest wait for the engine's module and GPU context.</summary>
    public static readonly TimeSpan GlLoadTimeout = TimeSpan.FromSeconds(12);

    private readonly IToastService _toasts;
    private readonly ILogger<MapEngineFactory> _logger;
    private readonly NavigationManager _nav;
    private readonly RadarOverlayHost _radarHost;
    private readonly MapSurfacesHolder _holder;
    private readonly IClientCapabilities? _clientCaps;
    private readonly Func<ILogger, Task<IGlBridge>> _loadGl;
    private readonly TimeProvider _time;
    private readonly OpenFreeMapSource? _vectorAddress;

    /// <param name="clientCaps">Sizes the History map's texture budget;
    /// absent reads as a fast client.</param>
    /// <param name="loadGl">Loads the renderer with its GPU context (tests
    /// pass a fake); defaults to the browser's.</param>
    /// <param name="time">The clock of <see cref="GlLoadTimeout"/>; the
    /// system's when null.</param>
    /// <param name="vectorAddress">Where the vector base map's tile address
    /// comes from; the chart asks it to look again.</param>
    public MapEngineFactory(IToastService toasts, ILogger<MapEngineFactory> logger, NavigationManager nav,
        RadarOverlayHost radarHost, MapSurfacesHolder holder,
        IClientCapabilities? clientCaps = null, Func<ILogger, Task<IGlBridge>>? loadGl = null,
        TimeProvider? time = null, OpenFreeMapSource? vectorAddress = null)
    {
        _toasts = toasts;
        _logger = logger;
        _nav = nav;
        _radarHost = radarHost;
        _holder = holder;
        _clientCaps = clientCaps;
        _loadGl = loadGl ?? LoadBrowserGlAsync;
        _time = time ?? TimeProvider.System;
        _vectorAddress = vectorAddress;
    }

    /// <summary>Wraps each Map page session before its surfaces are built;
    /// tests record the page's calls with it.</summary>
    internal Func<IMapEngineSession, IMapEngineSession>? Decorate { get; init; }

    /// <summary>Create the Map page's surfaces.</summary>
    /// <param name="mapLogger">The Map page's logger; the engine logs its
    /// handled errors under it.</param>
    /// <exception cref="JSDisconnectedException">The page goes away.</exception>
    public async Task<MapSurfaces> CreateAsync(ILogger mapLogger)
    {
        var (bridge, failure) = await TryLoadGlAsync(mapLogger);
        IMapEngineSession session = new GlMapEngineSession(bridge, mapLogger, _radarHost, _toasts.Warning,
            loadFailure: failure, refreshVectorAddress: _vectorAddress is { } address ? address.Refresh : null);
        return new MapSurfaces(Decorate?.Invoke(session) ?? session, new MapControlState(), _holder.Withdraw);
    }

    /// <summary>Make <paramref name="surfaces"/> the map the topbar acts
    /// on. The page calls this once it knows it is still mounted, so
    /// surfaces of a page that left during the load never overwrite
    /// the next page's. Disposed surfaces are ignored.</summary>
    public void Publish(MapSurfaces surfaces)
    {
        if (!surfaces.IsDisposed) _holder.Publish(surfaces);
    }

    /// <summary>Create the History page's map.</summary>
    /// <param name="pageLogger">The History page's logger.</param>
    /// <exception cref="JSDisconnectedException">The page goes away.</exception>
    public async Task<IHistoryMapJs> CreateHistoryMapAsync(ILogger pageLogger)
    {
        var (bridge, failure) = await TryLoadGlAsync(pageLogger);
        return new GlHistoryMap(bridge, TileBudget.For(_clientCaps?.IsSlowClient ?? false), pageLogger,
            loadFailure: failure);
    }

    // No renderer when it did not load or the browser gives it no fitting
    // context, and which of the two: the page stays up without a chart.
    private async Task<(IGlBridge? Bridge, MapEngineFailure Failure)> TryLoadGlAsync(ILogger logger)
    {
        try
        {
            return (await LoadGlAsync(logger), default);
        }
        catch (JSDisconnectedException) { throw; }
        catch (Exception ex)
        {
            _logger.LogHandledError("[mapEngine] the chart engine failed to load", ex);
            return (null, ex is WebGlUnavailableException ? MapEngineFailure.NoWebGl2 : MapEngineFailure.NotLoaded);
        }
    }

    // A load that comes in late is let go, so its renderer and context do
    // not outlive a page that already gave up on it.
    private async Task<IGlBridge> LoadGlAsync(ILogger logger)
    {
        var load = _loadGl(logger);
        try
        {
            return await load.WaitAsync(GlLoadTimeout, _time);
        }
        catch (TimeoutException)
        {
            _ = ReleaseLateAsync(load);
            throw new TimeoutException($"The chart engine did not load in {GlLoadTimeout.TotalSeconds:F0} s");
        }
    }

    private async Task ReleaseLateAsync(Task<IGlBridge> load)
    {
        try { (await load).Unmount(); }
        catch (Exception ex) { _logger.LogHandledError("[mapEngine] a late engine load failed or could not be released", ex); }
    }

    // The renderer exists only in the browser; anywhere else (tests without a
    // loader) it fails like a module that does not load.
    private async Task<IGlBridge> LoadBrowserGlAsync(ILogger logger)
    {
        if (!OperatingSystem.IsBrowser()) throw new PlatformNotSupportedException("The chart engine needs a browser");
        var url = new Uri(new Uri(_nav.BaseUri), GlBridge.ModulePath).AbsoluteUri;
        return await GlBridge.LoadAsync(url, logger, GlLoadTimeout);
    }
}
