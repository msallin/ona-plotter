using OnaPlotter.Engine;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Services.Js;

/// <summary>
/// What the chart engine needs to start: the container, the starting view,
/// how far it zooms in and what it calls on the page.
/// </summary>
/// <param name="MaxZoom">Viewport cap (<c>ChartUpscale.MapMaxZoom</c>).</param>
/// <param name="Callbacks">What the chart reports to the page: its view,
/// popups and resource actions.</param>
/// <param name="Edits">The edit the helm has in progress, which owns the
/// presses: the chart's context menu stays shut while it is active.</param>
/// <param name="Popups">The page's host for the chart's popups and
/// tooltips.</param>
public sealed record MapInitRequest(
    string ElementId,
    double Lat,
    double Lon,
    int Zoom,
    bool IsSlowClient,
    int MaxZoom,
    IMapPageCallbacks Callbacks,
    IEditSessionState Edits,
    IMapPopupHost Popups);

/// <summary>
/// The chart engine's implementation of the map surfaces, as
/// <see cref="MapSurfaces"/> exposes them, plus its lifecycle: the seam
/// between the page and the engine. Created by
/// <see cref="MapEngineFactory"/>; one per Map page mount.
/// </summary>
public interface IMapEngineSession
{
    IMapControlsJs Controls { get; }
    IMapAisJs Ais { get; }
    IMapOverlaysJs Overlays { get; }
    IMapResourceJs Resources { get; }
    IMapRouteJs Route { get; }
    IMapAnchorJs Anchor { get; }
    IMapMarinePoiJs MarinePoi { get; }
    IMapEditJs Edit { get; }
    IMapEngineHealth Health { get; }
    IMapTestApi TestApi { get; }

    /// <summary>Mount the map. Raises <see cref="IMapEngineHealth.FirstFrame"/>
    /// once the engine has drawn, <see cref="IMapEngineHealth.Failed"/> when
    /// it cannot start; it does not throw for that.</summary>
    Task InitAsync(MapInitRequest request);

    /// <summary>Make this engine's radar host the one
    /// <see cref="Radar.SwitchableRadarOverlayHost"/> forwards to.</summary>
    void AttachRadarHost();

    /// <summary>Rebuild every GPU resource from the engine's own state
    /// (the reset for a tile stall): the engine drops its context and
    /// restores it, raising <see cref="IMapEngineHealth.ContextLost"/> and
    /// <see cref="IMapEngineHealth.ContextRestored"/> as for a real loss.
    /// False, with nothing done, for an engine that isn't running.</summary>
    bool Reinit();

    /// <summary>Turn every surface into a silent no-op.</summary>
    void MarkDisposed();

    /// <summary>Clear the overlays the page owns, unhook the engine's
    /// document listeners and release the engine. Runs after
    /// <see cref="MarkDisposed"/>, so it does not go through the
    /// surfaces. Never throws for a page that is going away.</summary>
    ValueTask TeardownAsync();
}

/// <summary>
/// The live map of one Map page mount: one implementation of every
/// <c>IMap*Js</c> surface, the engine's health signals and test hooks, the
/// control-state record, and the teardown.
/// <para>Teardown runs in two steps, matching the page's dispose order:
/// <see cref="MarkDisposed"/> first (in-flight calls parked between
/// awaits become no-ops while the page stops its timers), then
/// <see cref="DisposeAsync"/> (the engine clears its overlays and is
/// released). <see cref="DisposeAsync"/> alone does both.</para>
/// </summary>
public sealed class MapSurfaces : IAsyncDisposable
{
    private readonly IMapEngineSession _session;
    private readonly StateRecordingControls _controls;
    private readonly StateRecordingAis _ais;
    private readonly Action<MapSurfaces>? _onRetired;
    private bool _markedDisposed;
    private bool _tornDown;

    public MapSurfaces(IMapEngineSession session, MapControlState controlState,
        Action<MapSurfaces>? onRetired = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        ArgumentNullException.ThrowIfNull(controlState);
        ControlState = controlState;
        _controls = new StateRecordingControls(session.Controls, controlState);
        _ais = new StateRecordingAis(session.Ais, controlState);
        _onRetired = onRetired;
    }

    public IMapControlsJs Controls => _controls;
    public IMapAisJs Ais => _ais;
    public IMapOverlaysJs Overlays => _session.Overlays;
    public IMapResourceJs Resources => _session.Resources;
    public IMapRouteJs Route => _session.Route;
    public IMapAnchorJs Anchor => _session.Anchor;
    public IMapMarinePoiJs MarinePoi => _session.MarinePoi;
    public IMapEditJs Edit => _session.Edit;
    public IMapEngineHealth Health => _session.Health;
    public IMapTestApi TestApi => _session.TestApi;

    /// <summary>The state recorded by <see cref="Controls"/> and
    /// <see cref="Ais"/> (<see cref="StateRecordingControls"/>,
    /// <see cref="StateRecordingAis"/>, around the engine's own); replayed
    /// after an engine reset.</summary>
    public MapControlState ControlState { get; }

    public bool IsDisposed => _markedDisposed;

    public Task InitAsync(MapInitRequest request) => _session.InitAsync(request);

    public void AttachRadarHost() => _session.AttachRadarHost();

    /// <summary><see cref="IMapEngineSession.Reinit"/>; false once
    /// <see cref="MarkDisposed"/> ran.</summary>
    public bool Reinit() => !_markedDisposed && _session.Reinit();

    /// <summary>Idempotent. Withdraws these surfaces from
    /// <see cref="IMapSurfacesHolder"/> so the topbar stops reaching a
    /// map that is going away.</summary>
    public void MarkDisposed()
    {
        if (_markedDisposed) return;
        _markedDisposed = true;
        _session.MarkDisposed();
        _onRetired?.Invoke(this);
    }

    public async ValueTask DisposeAsync()
    {
        MarkDisposed();
        if (_tornDown) return;
        _tornDown = true;
        await _session.TeardownAsync();
    }
}

/// <summary>
/// The Map page's live <see cref="MapSurfaces"/>, for components outside
/// the page (the topbar zoom and search) that act on the chart. Null
/// while no Map page has a map.
/// </summary>
public interface IMapSurfacesHolder
{
    MapSurfaces? Current { get; }
}

/// <summary>
/// <see cref="IMapSurfacesHolder"/> written by <see cref="MapEngineFactory.Publish"/>
/// and <see cref="MapSurfaces.MarkDisposed"/> (withdraw).
/// A withdraw only clears the surfaces it names, so a page going away
/// after the next page published cannot blank the new map.
/// </summary>
public sealed class MapSurfacesHolder : IMapSurfacesHolder
{
    public MapSurfaces? Current { get; private set; }

    public void Publish(MapSurfaces surfaces) => Current = surfaces;

    public void Withdraw(MapSurfaces surfaces)
    {
        if (ReferenceEquals(Current, surfaces)) Current = null;
    }
}
