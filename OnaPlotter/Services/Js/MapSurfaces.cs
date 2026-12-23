using OnaPlotter.Engine;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Services.Js;

/// <summary>
/// What <c>initMap</c> needs: the container, the starting view, the
/// page's callback reference and the C#-owned constants.
/// </summary>
/// <param name="DotNetRef">The page's <c>DotNetObjectReference</c>; typed
/// <c>object</c> so this namespace does not depend on the page type.</param>
/// <param name="Callbacks">The page's callbacks for an engine that runs in
/// .NET (the GL chart's view, popups and resource actions). Leaflet calls
/// <paramref name="DotNetRef"/> instead.</param>
/// <param name="Edits">The edit the helm has in progress, which owns the
/// presses: the GL context menu stays shut while it is active.</param>
/// <param name="Popups">The page's popup host for an engine that draws its
/// features itself (the GL chart's popups and tooltips). Leaflet draws its
/// own.</param>
public sealed record MapInitRequest(
    string ElementId,
    double Lat,
    double Lon,
    int Zoom,
    object DotNetRef,
    bool IsSlowClient,
    MapInitOptions Options,
    IMapPageCallbacks Callbacks,
    IEditSessionState Edits,
    IMapPopupHost Popups);

/// <summary>
/// One chart engine's implementation of the map surfaces, as
/// <see cref="MapSurfaces"/> exposes them, plus its lifecycle. Created by
/// <see cref="MapEngineFactory"/>; one per Map page mount.
/// </summary>
public interface IMapEngineSession
{
    MapEngineKind Kind { get; }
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
    /// <summary>Null while the engine has no bench scene on the Map page.</summary>
    IBenchApi? Bench { get; }

    /// <summary>Mount the map. Raises <see cref="IMapEngineHealth.FirstFrame"/>
    /// once the engine has drawn.</summary>
    Task InitAsync(MapInitRequest request);

    /// <summary>Make this engine's radar host the one
    /// <see cref="Radar.SwitchableRadarOverlayHost"/> forwards to.</summary>
    void AttachRadarHost();

    /// <summary>Rebuild every GPU resource from the engine's own state
    /// (the reset for a tile stall): the engine drops its context and
    /// restores it, raising <see cref="IMapEngineHealth.ContextLost"/> and
    /// <see cref="IMapEngineHealth.ContextRestored"/> as for a real loss.
    /// False, with nothing done, for an engine that cannot (Leaflet) or
    /// isn't running.</summary>
    bool Reinit();

    /// <summary>Turn every surface into a silent no-op.</summary>
    void MarkDisposed();

    /// <summary>Clear the overlays the page owns, unhook the engine's
    /// document listeners and release the engine. Runs after
    /// <see cref="MarkDisposed"/>, so it does not go through the
    /// surfaces. Never throws for a page that is going away.</summary>
    ValueTask TeardownAsync();

    /// <summary>Release this session's handle on the engine without
    /// touching the engine's state: for a session that never initialised
    /// while another page may already own the engine.</summary>
    ValueTask ReleaseAsync();
}

/// <summary>
/// The live map of one Map page mount: one implementation of every
/// <c>IMap*Js</c> surface for the chosen engine, its health signals and
/// test hooks, the control-state record, and the teardown.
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
        // One state recorder for every engine: the replay after a reset
        // reads the same record whichever engine drew.
        _controls = new StateRecordingControls(session.Controls, controlState);
        _ais = new StateRecordingAis(session.Ais, controlState);
        _onRetired = onRetired;
    }

    public MapEngineKind Kind => _session.Kind;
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
    public IBenchApi? Bench => _session.Bench;

    /// <summary>The state recorded by <see cref="Controls"/> and
    /// <see cref="Ais"/> (<see cref="StateRecordingControls"/>,
    /// <see cref="StateRecordingAis"/>, around every engine); replayed
    /// after an engine reset.</summary>
    public MapControlState ControlState { get; }

    /// <summary>The boot-guard bookkeeping started by
    /// <see cref="IMapEngineHealth.Settled"/>; completed before
    /// it.</summary>
    public Task BootRecorded { get; internal set; } = Task.CompletedTask;

    /// <summary>How the boot that created these surfaces was counted;
    /// null for surfaces not built by <see cref="MapEngineFactory"/>.</summary>
    internal MapEngineBootDecision? BootDecision { get; set; }

    /// <summary>Takes the reload into Leaflet after the engine failed, to
    /// call when nothing of the page's is lost by it; null has it reload at
    /// once.</summary>
    public Action<Action>? OnFallback { get; set; }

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

    /// <summary>Gate the surfaces and release the engine handle without
    /// the teardown calls; see <see cref="IMapEngineSession.ReleaseAsync"/>.</summary>
    internal async ValueTask ReleaseAsync()
    {
        MarkDisposed();
        if (_tornDown) return;
        _tornDown = true;
        await _session.ReleaseAsync();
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
