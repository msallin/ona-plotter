using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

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
/// <see cref="ISignalkClient.OnResourceDelta"/>; this store branches
/// on type and parses value into the same DTO that the REST API
/// returns.</para>
///
/// <para><b>Architecture</b>: <see cref="ResourceTypeCache{T}"/> holds
/// the entries of one type and fires its events,
/// <see cref="ResourceListReader{T}"/> reads its list and
/// <see cref="ResourceWriter{T}"/> writes to the server; this class owns
/// one of each per type and brings the deltas to them.</para>
/// </summary>
public sealed class ResourceStore : IAsyncDisposable, IWaypointReader, IRegionStore, OnaPlotter.Services.Startup.IResourceRefresher
{
    private readonly IRouteApi _routesApi;
    private readonly IWaypointApi _waypointsApi;
    private readonly INoteApi _notesApi;
    private readonly IRegionApi _regionsApi;
    private readonly ISignalkClient _signalk;
    private readonly ILogger<ResourceStore> _logger;
    private readonly TimeProvider _time;

    // Per-type caches. Each owns its own dictionary, snapshot list,
    // Changed/Removed events, and the "log subscriber-throw" guard.
    // Blazor WASM is single-threaded so these don't need locks.
    private readonly ResourceTypeCache<SignalkRoute> _routeCache;
    private readonly ResourceTypeCache<SignalkWaypoint> _waypointCache;
    private readonly ResourceTypeCache<SignalkNote> _noteCache;
    private readonly ResourceTypeCache<SignalkRegion> _regionCache;

    private readonly ResourceListReader<SignalkRoute> _routeLists;
    private readonly ResourceListReader<SignalkWaypoint> _waypointLists;
    private readonly ResourceListReader<SignalkNote> _noteLists;
    private readonly ResourceListReader<SignalkRegion> _regionLists;

    private readonly ResourceWriter<SignalkRoute> _routeWrites;
    private readonly ResourceWriter<SignalkWaypoint> _waypointWrites;
    private readonly ResourceWriter<SignalkNote> _noteWrites;
    private readonly ResourceWriter<SignalkRegion> _regionWrites;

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
    public bool HasReadRegions => _regionLists.HasBeenRead;

    public ResourceStore(
        IRouteApi routes,
        IWaypointApi waypoints,
        INoteApi notes,
        IRegionApi regions,
        ISignalkClient signalk,
        ILogger<ResourceStore> logger,
        TimeProvider? time = null)
    {
        _routesApi = routes;
        _waypointsApi = waypoints;
        _notesApi = notes;
        _regionsApi = regions;
        _signalk = signalk;
        _logger = logger;
        _time = time ?? TimeProvider.System;

        // Per-cache content-equality functions enable source-side
        // dedup: a reconnect-edge reconcile that finds the server's
        // copy is byte-identical to the cache no longer fires Changed,
        // so the page-side handlers don't launch one fire-and-forget
        // task per cached entry. See ResourceContentEquality for the
        // comparison contract + future-proofing notes when adding new
        // DTO fields.
        _routeCache = new ResourceTypeCache<SignalkRoute>(
            "route", logger, ResourceContentEquality.RouteEquals);
        _waypointCache = new ResourceTypeCache<SignalkWaypoint>(
            "waypoint", logger, ResourceContentEquality.WaypointEquals,
            // It may be a person overboard.
            hasPlace: w => w.Latitude is not null && w.Longitude is not null);
        _noteCache = new ResourceTypeCache<SignalkNote>(
            "note", logger, ResourceContentEquality.NoteEquals);
        _regionCache = new ResourceTypeCache<SignalkRegion>(
            "region", logger, ResourceContentEquality.RegionEquals);

        // First in line, so that every other subscriber sees the new version.
        CountChangesOf(_routeCache);
        CountChangesOf(_waypointCache);
        CountChangesOf(_noteCache);
        CountChangesOf(_regionCache);

        _routeLists = new("routes", _routeCache, routes.GetAllAsync, r => r.Id, _failedLoads, FireFailedLoadsUpdated, LinkAttempt, TellReloaded, logger, _time);
        _waypointLists = new("waypoints", _waypointCache, waypoints.GetAllAsync, w => w.Id, _failedLoads, FireFailedLoadsUpdated, LinkAttempt, TellReloaded, logger, _time);
        _noteLists = new("notes", _noteCache, notes.GetAllAsync, n => n.Id, _failedLoads, FireFailedLoadsUpdated, LinkAttempt, TellReloaded, logger, _time);
        _regionLists = new("regions", _regionCache, regions.GetAllAsync, r => r.Id, _failedLoads, FireFailedLoadsUpdated, LinkAttempt, TellReloaded, logger, _time);

        _routeWrites = new(_routeLists, routes.GetAsync, routes.DeleteAsync, _time);
        _waypointWrites = new(_waypointLists, waypoints.GetAsync, waypoints.DeleteAsync, _time);
        _noteWrites = new(_noteLists, notes.GetAsync, notes.DeleteAsync, _time);
        _regionWrites = new(_regionLists, regions.GetAsync, regions.DeleteAsync, _time);

        _signalk.OnResourceDelta += HandleResourceDelta;
        _signalk.OnConnectionChanged += HandleConnectionChange;
    }

    private void CountChangesOf<T>(ResourceTypeCache<T> cache) where T : class
    {
        cache.Changed += _ => Version++;
        cache.Removed += _ => Version++;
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
    public IReadOnlyList<SignalkRoute> Routes => _routeCache.Snapshot;

    public IReadOnlyList<SignalkWaypoint> Waypoints => _waypointCache.Snapshot;

    public IReadOnlyList<SignalkNote> Notes => _noteCache.Snapshot;

    public IReadOnlyList<SignalkRegion> Regions => _regionCache.Snapshot;

    public SignalkRoute? GetRoute(string id) => _routeCache.Get(id);

    public SignalkWaypoint? GetWaypoint(string id) => _waypointCache.Get(id);

    public SignalkNote? GetNote(string id) => _noteCache.Get(id);

    public SignalkRegion? GetRegion(string id) => _regionCache.Get(id);

    /// <inheritdoc/>
    public void ApplyLocal(SignalkWaypoint wp)
    {
        if (wp is null || string.IsNullOrEmpty(wp.Id)) return;
        // Goes through the same cache primitive the WS-delta path uses
        // so subscribers (chart, Resources list) see one Changed event
        // and redraw exactly as they would for a server-pushed update.
        // Content-equality dedup means the eventual server WS echo of
        // the same resource is a no-op when fields are byte-identical;
        // when they differ (e.g. the server stamped a later CreatedAt
        // because the offline retry took a while to land), the echo
        // fires a redraw with the server's canonical version.
        _waypointCache.ApplyLocal(wp.Id, wp);
    }

    /// <inheritdoc/>
    public void ConfirmLocal(string id) => _waypointCache.Confirm(id);

    // --- Writes --------------------------------------------------------
    //
    // Every page writes through here (ResourceWriter). A create is a PUT at an
    // id the app chose (ResourceId.New): the same id again after a lost answer
    // leaves one resource, not two.

    /// <summary>Creates a circle region and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkRegion>> CreateCircleRegionAsync(NewRegion region,
        double lat, double lon, double radiusMeters, CancellationToken ct = default) =>
        _regionWrites.CreateAsync(region.Id, () => _regionsApi.CreateCircleAsync(region, lat, lon, radiusMeters, ct), ct);

    /// <summary>Creates a polygon region and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkRegion>> CreatePolygonRegionAsync(NewRegion region,
        double[][] vertices, CancellationToken ct = default) =>
        _regionWrites.CreateAsync(region.Id, () => _regionsApi.CreatePolygonAsync(region, vertices, ct), ct);

    /// <summary>Writes an edit over the region as the server has it now and
    /// puts the result in the cache.</summary>
    public Task<ResourceWriteResult<SignalkRegion>> UpdateRegionAsync(string id, RegionEdit edit, CancellationToken ct = default) =>
        _regionWrites.UpdateAsync(id, stored => _regionsApi.UpdatePolygonAsync(stored, edit, ct), ct);

    /// <summary>Deletes a region on the server, then from the cache.</summary>
    public Task<ApiResult> DeleteRegionAsync(string id) => _regionWrites.DeleteAsync(id);

    /// <summary>Creates a route at <paramref name="id"/> and puts it in the
    /// cache. With <paramref name="copyOf"/> it keeps what the other values do
    /// not replace of that one.</summary>
    public Task<ResourceWriteResult<SignalkRoute>> CreateRouteAsync(string id, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, SignalkRoute? copyOf = null,
        CancellationToken ct = default) =>
        _routeWrites.CreateAsync(id,
            () => _routesApi.CreateAsync(id, name, coordsLatLon, pointMeta, description, copyOf, ct), ct);

    /// <summary>Creates the route <paramref name="body"/> describes, as it is,
    /// at <paramref name="id"/> and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkRoute>> CreateRouteAsync(string id, JsonObject body, CancellationToken ct = default) =>
        _routeWrites.CreateAsync(id, () => _routesApi.CreateAsync(id, body, ct), ct);

    /// <summary>Writes an edit over the route as the server has it now and
    /// puts the result in the cache.</summary>
    public async Task<ResourceWriteResult<SignalkRoute>> UpdateRouteAsync(string id, RouteChanges changes, CancellationToken ct = default)
    {
        _routesBeingUpdated.Add(id);
        try { return await _routeWrites.UpdateAsync(id, stored => _routesApi.UpdateAsync(stored, changes, ct), ct); }
        finally { _routesBeingUpdated.Remove(id); }
    }

    // An id once for each update under way.
    private readonly List<string> _routesBeingUpdated = [];

    /// <summary>Whether a change of the helm's to the route is on its way to the
    /// server.</summary>
    public bool IsRouteBeingUpdated(string id) => _routesBeingUpdated.Contains(id);

    /// <summary>Deletes a route on the server, then from the cache.</summary>
    public Task<ApiResult> DeleteRouteAsync(string id) => _routeWrites.DeleteAsync(id);

    /// <summary>Creates a waypoint and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkWaypoint>> CreateWaypointAsync(NewWaypoint waypoint, CancellationToken ct = default) =>
        _waypointWrites.CreateAsync(waypoint.Id, () => _waypointsApi.CreateAsync(waypoint, ct), ct);

    /// <summary>Writes a new name, description and position, null for what is
    /// left alone, over the waypoint as the server has it now and puts the
    /// result in the cache. Refused for a MOB waypoint, and for one that is not
    /// where the move starts from (<see cref="WriteOutcome.Changed"/>).</summary>
    public Task<ResourceWriteResult<SignalkWaypoint>> UpdateWaypointAsync(
        string id, string? name, string? description, WaypointMove? move = null,
        CancellationToken ct = default) =>
        _waypointWrites.UpdateAsync(id, stored => stored.IsMob
            ? Task.FromResult(ResourceWriteResult<SignalkWaypoint>.Refused("it is a MOB waypoint (correlation preserved)"))
            : _waypointsApi.UpdateAsync(stored, name, description, move, ct), ct);

    /// <summary>Deletes a waypoint on the server, then from the cache. Also a
    /// MOB one: whether that may go is up to the page.</summary>
    public Task<ApiResult> DeleteWaypointAsync(string id) => _waypointWrites.DeleteAsync(id);

    /// <summary>Creates a note and puts it in the cache.</summary>
    public Task<ResourceWriteResult<SignalkNote>> CreateNoteAsync(NewNote note, CancellationToken ct = default) =>
        _noteWrites.CreateAsync(note.Id, () => _notesApi.CreateAsync(note, ct), ct);

    /// <summary>Writes a new title and description, null for what is left
    /// alone, over the note as the server has it now and puts the result in the
    /// cache.</summary>
    public Task<ResourceWriteResult<SignalkNote>> UpdateNoteAsync(
        string id, string? title, string? description, CancellationToken ct = default) =>
        _noteWrites.UpdateAsync(id, stored => _notesApi.UpdateAsync(stored, title, description, ct), ct);

    /// <summary>Deletes a note on the server, then from the cache.</summary>
    public Task<ApiResult> DeleteNoteAsync(string id) => _noteWrites.DeleteAsync(id);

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
        add { _routeCache.Changed += value; }
        remove { _routeCache.Changed -= value; }
    }

    /// <summary>Fires when a route is deleted (delta value=null OR a
    /// REST reconcile finds the id is no longer in the server's
    /// list). Cache entry is already gone when this fires.</summary>
    public event Action<string>? OnRouteRemoved
    {
        add { _routeCache.Removed += value; }
        remove { _routeCache.Removed -= value; }
    }

    public event Action<string>? OnWaypointChanged
    {
        add { _waypointCache.Changed += value; }
        remove { _waypointCache.Changed -= value; }
    }

    public event Action<string>? OnWaypointRemoved
    {
        add { _waypointCache.Removed += value; }
        remove { _waypointCache.Removed -= value; }
    }

    public event Action<string>? OnNoteChanged
    {
        add { _noteCache.Changed += value; }
        remove { _noteCache.Changed -= value; }
    }

    public event Action<string>? OnNoteRemoved
    {
        add { _noteCache.Removed += value; }
        remove { _noteCache.Removed -= value; }
    }

    public event Action<string>? OnRegionChanged
    {
        add { _regionCache.Changed += value; }
        remove { _regionCache.Changed -= value; }
    }

    public event Action<string>? OnRegionRemoved
    {
        add { _regionCache.Removed += value; }
        remove { _regionCache.Removed -= value; }
    }

    /// <summary>What the server changed to data that Ona cannot use. A route
    /// or note is not in the store any more, a waypoint is as it was. Not a
    /// region: that is in the store with what is left of it.</summary>
    public IEnumerable<UnusableResource> Unusable =>
    [
        .. UnusableOf(_routeCache, r => r.Name),
        .. UnusableOf(_waypointCache, w => w.Name),
        .. UnusableOf(_noteCache, n => n.Title),
    ];

    private static IEnumerable<UnusableResource> UnusableOf<T>(ResourceTypeCache<T> cache, Func<T, string?> name)
        where T : class =>
        cache.Unusable.Select(e => new UnusableResource(cache.TypeLabel, e.Key,
            name(e.Value) is { Length: > 0 } given ? given : e.Key, cache.Get(e.Key) is not null));

    /// <summary>Fires when <see cref="Unusable"/> changed.</summary>
    public event Action? OnUnusableChanged
    {
        add
        {
            _routeCache.UnusableChanged += value;
            _waypointCache.UnusableChanged += value;
            _noteCache.UnusableChanged += value;
        }
        remove
        {
            _routeCache.UnusableChanged -= value;
            _waypointCache.UnusableChanged -= value;
            _noteCache.UnusableChanged -= value;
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
    public Task ReadOnceAsync(string type) => type switch
    {
        "routes" => _routeLists.ReadOnceAsync(),
        "waypoints" => _waypointLists.ReadOnceAsync(),
        "notes" => _noteLists.ReadOnceAsync(),
        "regions" => _regionLists.ReadOnceAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "no such list"),
    };

    private int LinkAttempt() => _signalk.LinkAttempt;

    private async Task RefreshAllCoreAsync(string cause, ListAge age)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogInformation("[resources] reconcile started cause={Cause}", cause);

        // Each type as soon as its own list is in: the hazard areas do not
        // wait for a slow list of notes.
        var routesTask = _routeLists.ReadAsync(age);
        var waypointsTask = _waypointLists.ReadAsync(age);
        var notesTask = _noteLists.ReadAsync(age);
        var regionsTask = _regionLists.ReadAsync(age);
        await Task.WhenAll(routesTask, waypointsTask, notesTask, regionsTask);
        if (_isDisposed) return;
        var (routeCounts, waypointCounts, noteCounts, regionCounts) =
            (routesTask.Result, waypointsTask.Result, notesTask.Result, regionsTask.Result);

        bool firstLoad = !IsLoaded;
        IsLoaded = true;
        TellReloaded();

        _logger.LogInformation(
            "[resources] reconcile complete cause={Cause} in {ElapsedMs}ms first_load={FirstLoad} " +
            "routes(total={RouteCount} +{RouteAdded}/~{RouteUpdated}/-{RouteRemoved}) " +
            "waypoints(total={WpCount} +{WpAdded}/~{WpUpdated}/-{WpRemoved}) " +
            "notes(total={NoteCount} +{NoteAdded}/~{NoteUpdated}/-{NoteRemoved}) " +
            "regions(total={RegionCount} +{RegionAdded}/~{RegionUpdated}/-{RegionRemoved})",
            cause, sw.ElapsedMilliseconds, firstLoad,
            _routeCache.Count, routeCounts.Added, routeCounts.Updated, routeCounts.Removed,
            _waypointCache.Count, waypointCounts.Added, waypointCounts.Updated, waypointCounts.Removed,
            _noteCache.Count, noteCounts.Added, noteCounts.Updated, noteCounts.Removed,
            _regionCache.Count, regionCounts.Added, regionCounts.Updated, regionCounts.Removed);
    }

    /// <summary>The reads that deltas or failed reads asked for, or null when
    /// none runs or waits, for tests to await.</summary>
    internal Task? ReRead
    {
        get
        {
            Task[] running = [.. new[] { _routeLists.ReRead, _waypointLists.ReRead, _noteLists.ReRead, _regionLists.ReRead }
                .OfType<Task>()];
            return running.Length == 0 ? null : Task.WhenAll(running);
        }
    }

    // --- Delta apply (WS push path) -----------------------------------

    /// <summary>
    /// Apply a single <c>resources.&lt;type&gt;.&lt;id&gt;</c> delta to
    /// the cache. <see cref="JsonElement.ValueKind"/> == Null is the
    /// delete signal (DTO can't fully represent it; treat as removal
    /// from the cache). Any non-Null value is parsed into the typed
    /// record same as REST returns.
    /// </summary>
    internal void HandleResourceDelta(string type, string id, JsonElement value)
    {
        if (string.IsNullOrEmpty(id)) return;
        switch (type)
        {
            case "routes": HandleRouteDelta(id, value); break;
            case "waypoints": HandleWaypointDelta(id, value); break;
            case "notes": HandleNoteDelta(id, value); break;
            case "regions": HandleRegionDelta(id, value); break;
            default:
                // Unknown type (e.g. resources.charts.* if a future
                // server emits it). Log once at debug; not an error.
                _logger.LogDebug("[resources] ignoring delta for unknown type '{Type}/{Id}'", type, id);
                break;
        }
    }

    private void HandleRouteDelta(string id, JsonElement value) =>
        ApplyDelta(id, value, _routeLists, ResourceNormalizer.ReadRoute, ResourceNormalizer.Route);

    private void HandleWaypointDelta(string id, JsonElement value) =>
        ApplyDelta(id, value, _waypointLists, ResourceNormalizer.ReadWaypoint, ResourceNormalizer.Waypoint);

    private void HandleNoteDelta(string id, JsonElement value) =>
        ApplyDelta(id, value, _noteLists, ResourceNormalizer.ReadNote, ResourceNormalizer.Note);

    private void HandleRegionDelta(string id, JsonElement value) =>
        ApplyDelta(id, value, _regionLists, ResourceNormalizer.ReadRegion, ResourceNormalizer.Region);

    // Whether the id is a path to one field of a resource, not a resource
    // whose id has a dot. A field of the feature may look like a resource:
    // "g1.feature.properties" = { "position": ... }
    private static bool IsField<T>(string id, JsonElement value, ResourceTypeCache<T> cache) where T : class =>
        id.Contains('.') && cache.Get(id) is null
        && (id.Contains(".feature.", StringComparison.OrdinalIgnoreCase)
            || (ResourceNormalizer.Field(value, "feature").ValueKind == JsonValueKind.Undefined
                && ResourceNormalizer.Field(value, "position").ValueKind == JsonValueKind.Undefined));

    // The cached resource that a path to a field is in.
    // "g1.feature.geometry" -> "g1"
    private static string? ParentOf<T>(string path, ResourceTypeCache<T> cache) where T : class
    {
        for (int dot = path.LastIndexOf('.'); dot > 0; dot = path.LastIndexOf('.', dot - 1))
        {
            if (cache.Get(path[..dot]) is not null) return path[..dot];
        }
        return null;
    }

    /// <summary>Applies one resource delta: <c>null</c> removes the
    /// entry, the path to a field changes that field of the stored
    /// resource (or has the list read again, when that is not here),
    /// anything else is deserialised and normalised exactly as
    /// the REST load does. One that cannot be read (logged per id, never
    /// thrown into the delta dispatcher) or drawn (a null from
    /// <paramref name="normalize"/>) is refused: its earlier version is not
    /// what the server has (<see cref="Unusable"/>). A region is never
    /// refused either way: a hazard alarm must not go on by an outline the
    /// server no longer has.</summary>
    private void ApplyDelta<T>(string id, JsonElement value,
        ResourceListReader<T> lists, Func<JsonElement, T?> read,
        Func<string, T, T?> normalize) where T : class, IStoredResource
    {
        var cache = lists.Cache;
        if (IsField(id, value, cache)) ApplyFieldDelta(id, value, lists, read, normalize);
        else if (value.ValueKind == JsonValueKind.Null) cache.Remove(id);
        // Clone: the delta's document is the frame's, and the model
        // keeps this JSON (IStoredResource) past the frame.
        else if (ReadOrNull(id, value.Clone(), cache, read, normalize) is { } entry) cache.Apply(id, entry);
        else cache.Refuse(id);
    }

    private void ApplyFieldDelta<T>(string id, JsonElement value,
        ResourceListReader<T> lists, Func<JsonElement, T?> read,
        Func<string, T, T?> normalize) where T : class, IStoredResource
    {
        var cache = lists.Cache;
        if (ParentOf(id, cache) is { } parent)
        {
            // Clone: see ApplyDelta.
            var field = new ResourceField(id[(parent.Length + 1)..], value.Clone());
            if (cache.Change(parent, field, WithFields)) return;
        }
        // It may be the removal of a resource whose id has a dot.
        else if (value.ValueKind == JsonValueKind.Null) cache.Remove(id);
        // The field alone is no resource, and the rest of it is not here
        // (yet), or of no use.
        lists.RequestReRead();

        T? WithFields(string entryId, T was, IReadOnlyList<ResourceField> fields)
        {
            JsonElement now;
            try
            {
                // One the app built itself has no JSON to change.
                if (was.Stored is not { } stored) return was;
                now = fields.Aggregate(stored, (json, field) => ResourceBodyMerge.WithField(json, field.Path, field.Value));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // Not what the server has, but it is here: a hazard stays.
                LogUnread(ex, cache.TypeLabel, entryId);
                return was;
            }
            return ReadOrNull(entryId, now, cache, read, normalize);
        }
    }

    private T? ReadOrNull<T>(string id, JsonElement json, ResourceTypeCache<T> cache,
        Func<JsonElement, T?> read, Func<string, T, T?> normalize) where T : class, IStoredResource
    {
        try
        {
            return read(json) is { } doc ? normalize(id, doc) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            LogUnread(ex, cache.TypeLabel, id);
            return null;
        }
    }

    private void LogUnread(Exception ex, string kind, string id) =>
        _logger.LogWarning(ex, "[resources] {Kind} delta parse failed for id '{Id}'", kind, id);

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
        await Task.WhenAll(_routeLists.DisposeAsync().AsTask(), _waypointLists.DisposeAsync().AsTask(),
            _noteLists.DisposeAsync().AsTask(), _regionLists.DisposeAsync().AsTask());
        if (_inFlightRefresh is { } refresh)
            await refresh.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }
}
