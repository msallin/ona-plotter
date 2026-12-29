using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Resources;

/// <summary>
/// Single source of truth for SignalK <c>resources.{routes,waypoints,
/// notes,regions}.*</c> on the helm. Composition over <see cref="SignalkClient"/>
/// (subscribes to its <see cref="SignalkClient.OnResourceDelta"/>) and
/// over the four <c>*Api</c> REST clients (initial load, reconnect
/// reconcile, writes). The pages read from this store, subscribe to its
/// typed change events and write through it.
///
/// <para>The WS delta changes the cache as another client saves; the
/// REST lists, read at the start and for every link that is not the one
/// of the last read, bring what changed while no delta could arrive.</para>
///
/// <para><b>Wire shape</b> per signalk-server's
/// <c>buildDeltaMsg</c>: path = <c>resources.&lt;type&gt;.&lt;id&gt;</c>,
/// value = full resource document on create / update, <c>null</c> on
/// delete. A path further down, which another source may send, has one
/// field of the resource. <see cref="OnaPlotter.Services.Signalk.SignalkDeltaDispatcher"/> peels
/// the path into (type, id, value) and re-fires as
/// <see cref="ISignalkClient.OnResourceDelta"/>; the set of that type
/// reads the value into the same DTO that the REST API returns.</para>
///
/// <para><b>Architecture</b>: a <see cref="ResourceSet{T}"/> per type has
/// its cache (<see cref="ResourceTypeCache{T}"/>), the reads of its list
/// (<see cref="ResourceListReader{T}"/>), its writes
/// (<see cref="ResourceWriter{T}"/>) and its deltas. This class owns the
/// four, does with all what concerns all, and is what the app sees of
/// them.</para>
/// </summary>
public sealed class ResourceStore : IAsyncDisposable, IWaypointCache, IRegionStore, OnaPlotter.Services.Startup.IResourceRefresher
{
    private readonly IRouteApi _routesApi;
    private readonly IWaypointApi _waypointsApi;
    private readonly INoteApi _notesApi;
    private readonly IRegionApi _regionsApi;
    private readonly ISignalkClient _signalk;
    private readonly ILogger<ResourceStore> _logger;

    private readonly ResourceSet<SignalkRoute> _routes;
    private readonly ResourceSet<SignalkWaypoint> _waypoints;
    private readonly ResourceSet<SignalkNote> _notes;
    private readonly ResourceSet<SignalkRegion> _regions;

    // The four, by the server's name of the type.
    private readonly OrderedDictionary<string, IResourceSet> _sets = [];

    /// <summary>The refresh that began last. <see cref="RefreshAllAsync"/>
    /// joins it while it runs, so that several callers read the lists, tell
    /// the pages and log once; <see cref="DisposeAsync"/> awaits it.</summary>
    private Task? _inFlightRefresh;

    /// <summary>True once <see cref="RefreshAllAsync"/> has completed
    /// at least one full pass. Components consult this to decide
    /// whether to render "loading" placeholders or the cached values.
    /// Set after the first REST batch lands so a delta-only race
    /// (helm gets a delta before the initial REST returns) doesn't
    /// flip it true with partial state.</summary>
    public bool IsLoaded { get; private set; }

    private bool _isDisposed;

    private readonly HashSet<string> _failedLoads = [];

    /// <summary>The types ("routes", "waypoints", "notes", "regions") whose
    /// list could not be read last time. What is here of them is from
    /// before, or from deltas alone: possibly nothing while the server has
    /// some. Each is read again every minute until it can be.</summary>
    public IReadOnlySet<string> FailedLoads => _failedLoads;

    /// <summary>Fires with the type after each read of its list that
    /// failed, and when one takes it out of <see cref="FailedLoads"/>. At once:
    /// a slow other list holds back <see cref="OnReloaded"/>.</summary>
    public event Action<string>? FailedLoadsUpdated;

    /// <summary>Whether the list of the regions was read at least once. Without
    /// that the hazard areas here are the few that deltas brought.</summary>
    public bool HasReadRegions => _regions.HasBeenRead;

    public ResourceStore(
        IRouteApi routes,
        IWaypointApi waypoints,
        INoteApi notes,
        IRegionApi regions,
        ISignalkClient signalk,
        ILogger<ResourceStore> logger,
        TimeProvider time)
    {
        _routesApi = routes;
        _waypointsApi = waypoints;
        _notesApi = notes;
        _regionsApi = regions;
        _signalk = signalk;
        _logger = logger;

        _routes = Add(new ResourceType<SignalkRoute>
        {
            Kind = ResourceKind.Route,
            GetAll = routes.GetAllAsync,
            Get = routes.GetAsync,
            Delete = routes.DeleteAsync,
            Read = ResourceNormalizer.ReadRoute,
            Normalize = ResourceNormalizer.Route,
            NameOf = r => r.Name,
        });
        _waypoints = Add(new ResourceType<SignalkWaypoint>
        {
            Kind = ResourceKind.Waypoint,
            GetAll = waypoints.GetAllAsync,
            Get = waypoints.GetAsync,
            Delete = waypoints.DeleteAsync,
            Read = ResourceNormalizer.ReadWaypoint,
            Normalize = ResourceNormalizer.Waypoint,
            NameOf = w => w.Name,
            IsSame = ResourceContentEquality.SameWaypoint,
            // It may be a person overboard.
            HasPlace = w => w.Latitude is not null && w.Longitude is not null,
        });
        _notes = Add(new ResourceType<SignalkNote>
        {
            Kind = ResourceKind.Note,
            GetAll = notes.GetAllAsync,
            Get = notes.GetAsync,
            Delete = notes.DeleteAsync,
            Read = ResourceNormalizer.ReadNote,
            Normalize = ResourceNormalizer.Note,
            NameOf = n => n.Title,
        });
        _regions = Add(new ResourceType<SignalkRegion>
        {
            Kind = ResourceKind.Region,
            GetAll = regions.GetAllAsync,
            Get = regions.GetAsync,
            Delete = regions.DeleteAsync,
            Read = ResourceNormalizer.ReadRegion,
            Normalize = ResourceNormalizer.Region,
            NameOf = r => r.Name,
        });

        _signalk.OnResourceDelta += HandleResourceDelta;
        _signalk.OnConnectionChanged += HandleConnectionChange;

        ResourceSet<T> Add<T>(ResourceType<T> type) where T : class, IStoredResource
        {
            var set = new ResourceSet<T>(type, _failedLoads, FireFailedLoadsUpdated, LinkAttempt, TellReloaded, logger, time);
            // First in line, so that every other subscriber sees the new version.
            set.Cache.Changed += _ => Version++;
            set.Cache.Removed += _ => Version++;
            _sets.Add(set.ListName, set);
            return set;
        }
    }

    // --- Public read snapshots ---------------------------------------

    /// <summary>Goes up with every Changed and Removed event, before its
    /// subscribers hear of it. What was derived from the snapshots at one
    /// version holds for as long as the version stays. One number for all four
    /// types: a reader of some of them derives once too often when another
    /// one changes, which is rare.</summary>
    public int Version { get; private set; }

    /// <summary>Snapshot of all routes currently in the cache. Cached
    /// across reads; invalidated on every dictionary mutation so a
    /// caller that holds onto an old reference continues to iterate
    /// the snapshot it was given (safe), and a fresh caller after a
    /// mutation gets a freshly rebuilt list. Order is
    /// dictionary-iteration order (effectively insertion order on
    /// .NET; not guaranteed but stable enough for helm-facing
    /// lists).</summary>
    public IReadOnlyList<SignalkRoute> Routes => _routes.Cache.Snapshot;

    public IReadOnlyList<SignalkWaypoint> Waypoints => _waypoints.Cache.Snapshot;

    public IReadOnlyList<SignalkNote> Notes => _notes.Cache.Snapshot;

    public IReadOnlyList<SignalkRegion> Regions => _regions.Cache.Snapshot;

    public SignalkRoute? GetRoute(string id) => _routes.Cache.Get(id);

    public SignalkWaypoint? GetWaypoint(string id) => _waypoints.Cache.Get(id);

    public SignalkNote? GetNote(string id) => _notes.Cache.Get(id);

    public SignalkRegion? GetRegion(string id) => _regions.Cache.Get(id);

    /// <inheritdoc/>
    public void ApplyLocal(SignalkWaypoint wp)
    {
        if (wp is null || string.IsNullOrEmpty(wp.Id)) return;
        // Goes through the same cache primitive the WS-delta path uses
        // so subscribers (chart, Resources list) see one Changed event
        // and redraw exactly as they would for a server-pushed update.
        // The server's echo replaces it: that has the JSON an edit needs.
        _waypoints.Cache.ApplyLocal(wp.Id, wp);
    }

    /// <inheritdoc/>
    public void ConfirmLocal(string id) => _waypoints.Cache.Confirm(id);

    // --- Writes --------------------------------------------------------
    //
    // Every page writes through here (ResourceWriter). A create is a PUT at an
    // id the app chose (ResourceId.New): the same id again after a lost answer
    // leaves one resource, not two.

    /// <summary>Creates a circle region and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkRegion>> CreateCircleRegionAsync(NewRegion region,
        double lat, double lon, double radiusMeters, CancellationToken ct = default) =>
        _regions.Writes.CreateAsync(region.Id, () => _regionsApi.CreateCircleAsync(region, lat, lon, radiusMeters, ct), ct);

    /// <summary>Creates a polygon region and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkRegion>> CreatePolygonRegionAsync(NewRegion region,
        double[][] vertices, CancellationToken ct = default) =>
        _regions.Writes.CreateAsync(region.Id, () => _regionsApi.CreatePolygonAsync(region, vertices, ct), ct);

    /// <summary>Writes an edit over the region as the server has it now and
    /// puts the result in the cache.</summary>
    public Task<ResourceWriteResult<SignalkRegion>> UpdateRegionAsync(string id, RegionEdit edit, CancellationToken ct = default) =>
        _regions.Writes.UpdateAsync(id, stored => _regionsApi.UpdatePolygonAsync(stored, edit, ct), ct);

    /// <summary>Deletes a region on the server, then from the cache.</summary>
    public Task<ApiResult> DeleteRegionAsync(string id) => _regions.Writes.DeleteAsync(id);

    /// <summary>Creates a route at <paramref name="id"/> and puts it in the
    /// cache. With <paramref name="copyOf"/> it keeps what the other values do
    /// not replace of that one.</summary>
    public Task<ResourceWriteResult<SignalkRoute>> CreateRouteAsync(string id, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, SignalkRoute? copyOf = null,
        CancellationToken ct = default) =>
        _routes.Writes.CreateAsync(id,
            () => _routesApi.CreateAsync(id, name, coordsLatLon, pointMeta, description, copyOf, ct), ct);

    /// <summary>Creates the route <paramref name="body"/> describes, as it is,
    /// at <paramref name="id"/> and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkRoute>> CreateRouteAsync(string id, JsonObject body, CancellationToken ct = default) =>
        _routes.Writes.CreateAsync(id, () => _routesApi.CreateAsync(id, body, ct), ct);

    /// <summary>Writes an edit over the route as the server has it now and
    /// puts the result in the cache.</summary>
    public async Task<ResourceWriteResult<SignalkRoute>> UpdateRouteAsync(string id, RouteChanges changes, CancellationToken ct = default)
    {
        _routesBeingUpdated.Add(id);
        try { return await _routes.Writes.UpdateAsync(id, stored => _routesApi.UpdateAsync(stored, changes, ct), ct); }
        finally { _routesBeingUpdated.Remove(id); }
    }

    // An id once for each update under way.
    private readonly List<string> _routesBeingUpdated = [];

    /// <summary>Whether a change of the helm's to the route is on its way to the
    /// server.</summary>
    public bool IsRouteBeingUpdated(string id) => _routesBeingUpdated.Contains(id);

    /// <summary>Deletes a route on the server, then from the cache.</summary>
    public Task<ApiResult> DeleteRouteAsync(string id) => _routes.Writes.DeleteAsync(id);

    /// <summary>Creates a waypoint and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkWaypoint>> CreateWaypointAsync(NewWaypoint waypoint, CancellationToken ct = default) =>
        _waypoints.Writes.CreateAsync(waypoint.Id, () => _waypointsApi.CreateAsync(waypoint, ct), ct);

    /// <summary>Writes a new name, description and position, null for what is
    /// left alone, over the waypoint as the server has it now and puts the
    /// result in the cache. Refused for a MOB waypoint, and for one that is not
    /// where the move starts from (<see cref="WriteOutcome.Changed"/>).</summary>
    public Task<ResourceWriteResult<SignalkWaypoint>> UpdateWaypointAsync(
        string id, string? name, string? description, WaypointMove? move = null,
        CancellationToken ct = default) =>
        _waypoints.Writes.UpdateAsync(id, stored => stored.IsMob
            ? Task.FromResult(ResourceWriteResult<SignalkWaypoint>.Refused("it is a MOB waypoint (correlation preserved)"))
            : _waypointsApi.UpdateAsync(stored, name, description, move, ct), ct);

    /// <summary>Deletes a waypoint on the server, then from the cache. Also a
    /// MOB one: whether that may go is up to the page.</summary>
    public Task<ApiResult> DeleteWaypointAsync(string id) => _waypoints.Writes.DeleteAsync(id);

    /// <summary>Creates a note and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkNote>> CreateNoteAsync(NewNote note, CancellationToken ct = default) =>
        _notes.Writes.CreateAsync(note.Id, () => _notesApi.CreateAsync(note, ct), ct);

    /// <summary>Writes a new title and description, null for what is left
    /// alone, over the note as the server has it now and puts the result in the
    /// cache.</summary>
    public Task<ResourceWriteResult<SignalkNote>> UpdateNoteAsync(
        string id, string? title, string? description, CancellationToken ct = default) =>
        _notes.Writes.UpdateAsync(id, stored => _notesApi.UpdateAsync(stored, title, description, ct), ct);

    /// <summary>Deletes a note on the server, then from the cache.</summary>
    public Task<ApiResult> DeleteNoteAsync(string id) => _notes.Writes.DeleteAsync(id);

    // --- Change events (per type) ------------------------------------
    //
    // Subscribers must handle thread-affinity themselves (Blazor
    // components: InvokeAsync(StateHasChanged) wrap). Removed events
    // fire AFTER the entry is dropped from the cache, so a handler
    // that re-checks via GetRoute(id) gets null. Custom event
    // accessors forward to the inner cache so the public surface
    // stays Action<string>?-shaped (existing subscribers don't need
    // to change).

    /// <summary>Fires when a route is created or updated. Argument is
    /// the resource id; the new document is in the cache when this
    /// fires (look it up via <see cref="GetRoute"/>).</summary>
    public event Action<string>? OnRouteChanged
    {
        add { _routes.Cache.Changed += value; }
        remove { _routes.Cache.Changed -= value; }
    }

    /// <summary>Fires when a route is deleted (delta value=null OR a
    /// REST reconcile finds the id is no longer in the server's
    /// list). Cache entry is already gone when this fires.</summary>
    public event Action<string>? OnRouteRemoved
    {
        add { _routes.Cache.Removed += value; }
        remove { _routes.Cache.Removed -= value; }
    }

    public event Action<string>? OnWaypointChanged
    {
        add { _waypoints.Cache.Changed += value; }
        remove { _waypoints.Cache.Changed -= value; }
    }

    public event Action<string>? OnWaypointRemoved
    {
        add { _waypoints.Cache.Removed += value; }
        remove { _waypoints.Cache.Removed -= value; }
    }

    public event Action<string>? OnNoteChanged
    {
        add { _notes.Cache.Changed += value; }
        remove { _notes.Cache.Changed -= value; }
    }

    public event Action<string>? OnNoteRemoved
    {
        add { _notes.Cache.Removed += value; }
        remove { _notes.Cache.Removed -= value; }
    }

    public event Action<string>? OnRegionChanged
    {
        add { _regions.Cache.Changed += value; }
        remove { _regions.Cache.Changed -= value; }
    }

    public event Action<string>? OnRegionRemoved
    {
        add { _regions.Cache.Removed += value; }
        remove { _regions.Cache.Removed -= value; }
    }

    /// <summary>What the server changed to data that Ona cannot use. A route
    /// or note is not in the store any more, a waypoint is as it was. Not a
    /// region: that is in the store with what is left of it.</summary>
    public IEnumerable<UnusableResource> Unusable => [.. _sets.Values.SelectMany(s => s.Unusable)];

    /// <summary>Fires when <see cref="Unusable"/> changed.</summary>
    public event Action? OnUnusableChanged
    {
        add
        {
            foreach (var set in _sets.Values) set.UnusableChanged += value;
        }
        remove
        {
            foreach (var set in _sets.Values) set.UnusableChanged -= value;
        }
    }

    /// <summary>One coalesced event for "a refresh just landed", or the list
    /// of one type was read again, or could not be. Useful
    /// for components that want to re-render their full list after the
    /// REST reconcile rather than wiring four typed handlers.</summary>
    public event Action? OnReloaded;

    // Not before the first refresh is through, which fires it at its end.
    private void TellReloaded()
    {
        if (IsLoaded) Fire(OnReloaded, nameof(OnReloaded));
    }

    private void FireFailedLoadsUpdated(string type) => Fire(FailedLoadsUpdated, h => h(type), nameof(FailedLoadsUpdated));

    private void Fire(Action? handlers, string name) => Fire(handlers, static h => h(), name);

    private void Fire<TDelegate>(TDelegate? handlers, Action<TDelegate> call, string name) where TDelegate : Delegate
    {
        if (_isDisposed) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { call(handler); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[resources] {Event} subscriber threw", name);
            }
        }
    }

    // --- REST reconcile ----------------------------------------------

    /// <summary>
    /// Full REST reload of all four resource types in parallel. Replaces
    /// the in-memory cache with the server's authoritative snapshot;
    /// fires per-type Changed events for additions, Removed events for
    /// ids dropped from the server, and a final <see cref="OnReloaded"/>
    /// at the end.
    ///
    /// <para>Called at app startup and by the Resources page. A link that
    /// connects has the lists read too that are from before it, for the deltas
    /// missed until then (<see cref="HandleConnectionChange"/>). Per-type
    /// failures (one API down) degrade gracefully: that type keeps its
    /// previous cache and is read again a minute later; other types
    /// refresh normally. A resource that a
    /// delta changed while the lists were read keeps the delta's
    /// version, the newer of the two.</para>
    ///
    /// <param name="cause">Free-form tag describing why the reconcile
    /// fired - "startup", "connect", "page-mount", "manual",
    /// or whatever the caller wants. Surfaces in the structured
    /// reconcile-complete log so a helm reading the journal can tell
    /// "ah, the reconcile that just landed was the connect-edge
    /// one" without correlating timestamps.</param>
    /// </summary>
    public Task RefreshAllAsync(string cause = "manual")
    {
        // The cause of the one that runs is what gets logged.
        if (_inFlightRefresh is { IsCompleted: false } running) return running;
        return _inFlightRefresh = RefreshAllCoreAsync(cause, ListAge.Running);
    }

    /// <summary><see cref="RefreshAllAsync"/> with lists that are read from
    /// now on: one that is being read may be older than what the caller knows
    /// of. Each type waits for its own at most.</summary>
    public Task RefreshAllAnewAsync(string cause) =>
        _inFlightRefresh = RefreshAllCoreAsync(cause, ListAge.Anew);

    /// <summary>Completes once the list of <paramref name="type"/>, as the
    /// server names it ("routes"), was read or is in <see cref="FailedLoads"/>.
    /// The other lists may still be out.</summary>
    public Task ReadOnceAsync(string type) => _sets.TryGetValue(type, out var set)
        ? set.ReadOnceAsync()
        : throw new ArgumentOutOfRangeException(nameof(type), type, "no such list");

    private int LinkAttempt() => _signalk.LinkAttempt;

    private async Task RefreshAllCoreAsync(string cause, ListAge age)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogInformation("[resources] reconcile started cause={Cause}", cause);

        // Each type as soon as its own list is in: the hazard areas do not
        // wait for a slow list of notes.
        var counts = await Task.WhenAll(_sets.Values.Select(s => s.ReadAsync(age)));
        if (_isDisposed) return;

        bool firstLoad = !IsLoaded;
        IsLoaded = true;
        TellReloaded();

        _logger.LogInformation(
            "[resources] reconcile complete cause={Cause} in {ElapsedMs}ms first_load={FirstLoad} {Counts}",
            cause, sw.ElapsedMilliseconds, firstLoad, string.Join(' ', counts));
    }

    /// <summary>The reads that deltas or failed reads asked for, or null when
    /// none runs or waits, for tests to await.</summary>
    internal Task? ReRead
    {
        get
        {
            Task[] running = [.. _sets.Values.Select(s => s.ReRead).OfType<Task>()];
            return running.Length == 0 ? null : Task.WhenAll(running);
        }
    }

    // --- Delta apply (WS push path) -----------------------------------

    /// <summary>
    /// Brings a <c>resources.&lt;type&gt;.&lt;id&gt;</c> delta to the set of
    /// its type (<see cref="ResourceSet{T}.ApplyDelta"/>).
    /// </summary>
    internal void HandleResourceDelta(string type, string id, JsonElement value)
    {
        if (string.IsNullOrEmpty(id)) return;
        if (_sets.TryGetValue(type, out var set)) set.ApplyDelta(id, value);
        // Another type of the server's, such as resources.charts.*.
        else _logger.LogDebug("[resources] ignoring delta for unknown type '{Type}/{Id}'", type, id);
    }

    // --- Reconcile on connect ----------------------------------------

    private bool _wasConnected;

    /// <summary>The most recently kicked reconcile-on-connect Task,
    /// or <c>null</c> if none has fired yet. Exposed internally so
    /// tests can <c>await</c> the reconcile to completion before
    /// asserting on the post-reconcile cache state. Production never
    /// reads this - the fire-and-forget runs on its own.</summary>
    internal Task? LastReconcileTask { get; private set; }

    private void HandleConnectionChange()
    {
        // The OnConnectionChanged event doesn't carry old/new state, so
        // we track edges ourselves: false -> true means "just connected"
        // and is when we want to backfill via REST any deltas that this
        // link does not bring.
        var nowConnected = _signalk.IsConnected;
        var transitionedToConnected = !_wasConnected && nowConnected;
        var transitionedToDisconnected = _wasConnected && !nowConnected;
        _wasConnected = nowConnected;
        // Log both edges - the disconnect log lets a helm reading the
        // journal correlate "lost connection at HH:MM:SS" with "deltas
        // stopped showing up", and the connect log paired with the
        // reconcile-complete line tells the same story for recovery.
        if (transitionedToDisconnected)
        {
            _logger.LogInformation("[resources] WS disconnected - deltas paused, cache stale until reconnect");
        }
        if (!transitionedToConnected) return;
        _logger.LogInformation("[resources] WS connected - reading the lists that are from before this link");

        // Runs inline up to its first await, on the receive loop: that only
        // starts the requests.
        LastReconcileTask = ReconcileOnConnectAsync();
    }

    private async Task ReconcileOnConnectAsync()
    {
        try { await (_inFlightRefresh = RefreshAllCoreAsync("connect", ListAge.OfThisLink)); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[resources] reconcile-on-connect failed");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _signalk.OnResourceDelta -= HandleResourceDelta;
        _signalk.OnConnectionChanged -= HandleConnectionChange;
        _isDisposed = true;

        // What runs is ended first, so that nothing changes the caches, which
        // no longer hear the deltas, after this.
        await Task.WhenAll(_sets.Values.Select(s => s.DisposeAsync().AsTask()));
        if (_inFlightRefresh is { } refresh)
            await refresh.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }
}
