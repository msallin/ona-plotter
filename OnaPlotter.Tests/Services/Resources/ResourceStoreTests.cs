using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// ResourceStore composes over <see cref="SignalkClient"/> (WS deltas)
/// and the four <c>*Api</c> REST clients (initial load + reconcile-on-
/// reconnect). Tests pin:
///
/// <list type="bullet">
///   <item><description><b>WS delta apply</b>: <c>resources.routes.&lt;id&gt;</c>
///     with a route document populates the cache + fires
///     <see cref="ResourceStore.OnRouteChanged"/>.</description></item>
///   <item><description><b>WS delta delete</b>: <c>value: null</c> drops
///     the cache entry + fires <see cref="ResourceStore.OnRouteRemoved"/>.</description></item>
///   <item><description><b>REST reconcile</b>: <see cref="ResourceStore.RefreshAllAsync"/>
///     replaces the cache with the server's snapshot, firing Removed
///     for ids no longer on the server.</description></item>
///   <item><description><b>Reconnect path</b>: a connection-state edge
///     from disconnected -&gt; connected triggers a REST reconcile.</description></item>
/// </list>
/// </summary>
public class ResourceStoreTests
{
    // --- Shared test fakes live in ResourceTestFakes.cs ------------------
    //
    // FakeRouteApi / FakeWaypointApi / FakeNoteApi / FakeRegionApi and
    // ThrowingRouteApi are shared with ResourceLifecycleTests.

    /// <summary>SignalkClient stub that exposes only the surface
    /// ResourceStore consumes: <see cref="SignalkClient.OnResourceDelta"/>
    /// and <see cref="SignalkClient.OnConnectionChanged"/>. The real
    /// SignalkClient ctor has many dependencies but does NOT spin the
    /// WS pump until StartAsync is called - a fully-wired no-op
    /// instance is enough for tests that only drive event invocations
    /// via the type's public surface (or through direct
    /// HandleResourceDelta calls in this test fixture).</summary>
    internal static SignalkClient NewStubClient()
    {
        return new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(),
            track: new TrackBuffer(TimeProvider.System),
            ais: new AisStore(),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(),
            atons: new AtonStore(),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(TimeProvider.System, new FakeBaseUrl()),
            time: TimeProvider.System);
    }

    // --- Tests --------------------------------------------------------

    [Test]
    public async Task RefreshAllAsync_Populates_Cache_From_Rest_Apis()
    {
        var routeApi = new FakeRouteApi();
        routeApi.Routes.Add(NewRoute("r1", "Berlin"));
        routeApi.Routes.Add(NewRoute("r2", "Paris"));

        var store = new ResourceStore(
            routeApi, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        await store.RefreshAllAsync();

        await Assert.That(store.IsLoaded).IsTrue();
        await Assert.That(store.Routes.Count).IsEqualTo(2);
        await Assert.That(store.GetRoute("r1")?.Name).IsEqualTo("Berlin");
        await Assert.That(routeApi.LoadCount).IsEqualTo(1);
    }

    [Test]
    public async Task Refresh_Replaces_Cache_And_Fires_Removed_For_Stale_Ids()
    {
        var routeApi = new FakeRouteApi();
        routeApi.Routes.Add(NewRoute("r1", "Berlin"));
        routeApi.Routes.Add(NewRoute("r2", "Paris"));

        var store = new ResourceStore(
            routeApi, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        await store.RefreshAllAsync();

        // Server drops r1; second refresh should remove it locally.
        var removedFired = new List<string>();
        store.OnRouteRemoved += removedFired.Add;
        routeApi.Routes.RemoveAll(r => r.Id == "r1");

        await store.RefreshAllAsync();

        await Assert.That(store.GetRoute("r1")).IsNull();
        await Assert.That(store.GetRoute("r2")).IsNotNull();
        await Assert.That(removedFired).Contains("r1");
    }

    [Test]
    public async Task Refresh_DoesNotUndoWhatADeltaChangedWhileItWasRead()
    {
        const string Line = ""","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[13.4,52.5],[13.5,52.6]]}}}""";
        var routeApi = new FakeRouteApi();
        foreach (var id in new[] { "edited", "deleted", "untouched", "gone" }) routeApi.Routes.Add(NewRoute(id, "old"));
        var store = new ResourceStore(
            routeApi, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        await store.RefreshAllAsync();
        void Push(string id, string json) =>
            store.HandleResourceDelta("routes", id, JsonDocument.Parse(json).RootElement);
        string Now() => string.Join(",", store.Routes.OrderBy(r => r.Id).Select(r => $"{r.Id}:{r.Name}"));

        // The server answers with what it had before the deltas.
        var answer = new TaskCompletionSource();
        routeApi.LoadHook = () => answer.Task;
        routeApi.Routes.RemoveAll(r => r.Id == "gone");
        var refresh = store.RefreshAllAsync();
        Push("edited", "{\"name\":\"new\"" + Line);
        Push("created", "{\"name\":\"new\"" + Line);
        Push("deleted", "null");
        answer.SetResult();
        await refresh;

        await Assert.That(Now()).IsEqualTo("created:new,edited:new,untouched:old");

        // The next one was asked after them.
        await store.RefreshAllAsync();
        await Assert.That(Now()).IsEqualTo("deleted:old,edited:old,untouched:old");
    }

    [Test]
    public async Task Delta_Apply_Adds_Route_To_Cache()
    {
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        var changedFired = new List<string>();
        store.OnRouteChanged += changedFired.Add;

        var doc = """{"name":"Berlin","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[13.4,52.5],[13.5,52.6]]}}}""";
        store.HandleResourceDelta("routes", "r1", JsonDocument.Parse(doc).RootElement);

        await Assert.That(store.GetRoute("r1")).IsNotNull();
        await Assert.That(store.GetRoute("r1")!.Name).IsEqualTo("Berlin");
        await Assert.That(changedFired).Contains("r1");
    }

    [Test]
    public async Task Delta_Apply_Skips_NonLineString_Routes()
    {
        // The helm-facing surface only renders LineStrings (mirrors
        // RouteApi.GetAllAsync's filter). Polygon / MultiLineString
        // route documents from a future SK schema should silently
        // skip rather than blow up the parser.
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        var doc = """{"name":"NotALine","feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[]}}}""";
        store.HandleResourceDelta("routes", "p1", JsonDocument.Parse(doc).RootElement);

        await Assert.That(store.GetRoute("p1")).IsNull();
    }

    [Test]
    public async Task Delta_Null_Value_Removes_Route()
    {
        var routeApi = new FakeRouteApi();
        routeApi.Routes.Add(NewRoute("r1", "Berlin"));

        var store = new ResourceStore(
            routeApi, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        await store.RefreshAllAsync();
        await Assert.That(store.GetRoute("r1")).IsNotNull();

        var removedFired = new List<string>();
        store.OnRouteRemoved += removedFired.Add;

        store.HandleResourceDelta("routes", "r1", JsonDocument.Parse("null").RootElement);

        await Assert.That(store.GetRoute("r1")).IsNull();
        await Assert.That(removedFired).Contains("r1");
    }

    [Test]
    public async Task Delta_Apply_Updates_Existing_Route_In_Place()
    {
        // Route exists in cache (e.g. via REST init); a delta with the
        // same id replaces the document and re-fires Changed. Mirrors
        // the multi-plotter sync path: plotter A PUTs, plotter B's
        // SignalkClient OnResourceDelta -> ResourceStore.HandleResourceDelta
        // -> the cached entry now reflects A's edit.
        var routeApi = new FakeRouteApi();
        routeApi.Routes.Add(NewRoute("r1", "Berlin"));

        var store = new ResourceStore(
            routeApi, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        await store.RefreshAllAsync();
        await Assert.That(store.GetRoute("r1")?.Name).IsEqualTo("Berlin");

        var changedFired = new List<string>();
        store.OnRouteChanged += changedFired.Add;

        var doc = """{"name":"Berlin Renamed","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[1.0,1.0],[2.0,2.0]]}}}""";
        store.HandleResourceDelta("routes", "r1", JsonDocument.Parse(doc).RootElement);

        await Assert.That(store.GetRoute("r1")?.Name).IsEqualTo("Berlin Renamed");
        await Assert.That(changedFired).Contains("r1");
    }

    [Test]
    [Arguments("routes", """{"name":"NAME","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[1,1],[2,2]]}}}""")]
    [Arguments("waypoints", """{"name":"NAME","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]}}}""")]
    [Arguments("notes", """{"title":"NAME","position":{"latitude":1,"longitude":1}}""")]
    [Arguments("regions", """{"name":"NAME","feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[1,1],[2,1],[2,2],[1,1]]]}}}""")]
    public async Task Version_Goes_Up_With_Every_Change_Before_It_Is_Told(string type, string json)
    {
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        var told = new List<int>();
        foreach (var subscribe in new Action<Action<string>>[]
                 {
                     h => store.OnRouteChanged += h, h => store.OnRouteRemoved += h,
                     h => store.OnWaypointChanged += h, h => store.OnWaypointRemoved += h,
                     h => store.OnNoteChanged += h, h => store.OnNoteRemoved += h,
                     h => store.OnRegionChanged += h, h => store.OnRegionRemoved += h,
                 })
            subscribe(_ => told.Add(store.Version));

        // Created, renamed, sent again as it is, deleted.
        foreach (var value in new[] { json, json.Replace("NAME", "Other"), json.Replace("NAME", "Other"), "null" })
            store.HandleResourceDelta(type, "x1", JsonDocument.Parse(value).RootElement);

        await Assert.That(told).IsEquivalentTo([1, 2, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(store.Version).IsEqualTo(3);
    }

    [Test]
    public async Task Delta_For_Unknown_Type_Is_Ignored()
    {
        // resources.charts.* or any future type that the store doesn't
        // know about: log + drop, don't throw.
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        var doc = """{"foo":"bar"}""";
        store.HandleResourceDelta("charts", "c1", JsonDocument.Parse(doc).RootElement);

        await Assert.That(store.Routes.Count).IsEqualTo(0);
        await Assert.That(store.Waypoints.Count).IsEqualTo(0);
        await Assert.That(store.Notes.Count).IsEqualTo(0);
        await Assert.That(store.Regions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Delta_Malformed_Payload_Is_Logged_And_Skipped()
    {
        // A garbage document for a known type: log + skip; cache stays
        // unchanged. Verifies the JsonException catch in the per-type
        // handler.
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        // A number where a SignalkRoute object is expected. JsonElement
        // .Deserialize<SignalkRoute>() throws JsonException; the handler
        // catches + logs + returns without mutating cache.
        store.HandleResourceDelta("routes", "r1", JsonDocument.Parse("42").RootElement);

        await Assert.That(store.GetRoute("r1")).IsNull();
    }

    [Test]
    public async Task Delta_Apply_Populates_Waypoint_Lat_Lon_From_Geometry()
    {
        // Waypoint deltas should round-trip the same shape as
        // WaypointApi.GetAllAsync: top-level Latitude / Longitude
        // populated from feature.geometry.coordinates (Point [lon,lat]).
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        var doc = """{"name":"Anchorage","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[-81.1,24.7]},"properties":{"description":"Quiet bay"}}}""";
        store.HandleResourceDelta("waypoints", "w1", JsonDocument.Parse(doc).RootElement);

        var wp = store.GetWaypoint("w1");
        await Assert.That(wp).IsNotNull();
        await Assert.That(wp!.Latitude).IsEqualTo(24.7);
        await Assert.That(wp.Longitude).IsEqualTo(-81.1);
        await Assert.That(wp.Description).IsEqualTo("Quiet bay");
    }

    [Test]
    public async Task Delta_Lifts_Mob_Metadata_From_Feature_Properties()
    {
        // MOB-as-waypoint composition contract: the WS-delta path must
        // lift isMob/isActive/mobAlarmId from feature.properties onto
        // the flat SignalkWaypoint projection so MobService and the
        // chart-marker layer can read them without walking the GeoJSON
        // tree. A regression in the helper (typo, dropped field) would
        // render a real MOB as a regular dot after a reconnect.
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        var doc = """{"name":"MOB: 14:32:07","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[8.5,47.5]},"properties":{"isMob":true,"isActive":true,"mobAlarmId":"alarm-id-abc"}}}""";
        store.HandleResourceDelta("waypoints", "mob1", JsonDocument.Parse(doc).RootElement);

        var wp = store.GetWaypoint("mob1");
        await Assert.That(wp).IsNotNull();
        await Assert.That(wp!.IsMob).IsTrue();
        await Assert.That(wp.IsMobActive).IsTrue();
        await Assert.That(wp.MobAlarmId).IsEqualTo("alarm-id-abc");
    }

    [Test]
    public async Task Delta_NonMob_Waypoint_Has_False_Mob_Flags()
    {
        // Pin the absent-key default contract: a regular waypoint
        // (no MOB block in feature.properties) lifts to false / null,
        // not to a "fail-safe-true" that would render every legacy
        // waypoint as a MOB.
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        var doc = """{"name":"Buoy","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[8.5,47.5]},"properties":{"description":""}}}""";
        store.HandleResourceDelta("waypoints", "buoy1", JsonDocument.Parse(doc).RootElement);

        var wp = store.GetWaypoint("buoy1");
        await Assert.That(wp).IsNotNull();
        await Assert.That(wp!.IsMob).IsFalse();
        await Assert.That(wp.IsMobActive).IsFalse();
        await Assert.That(wp.MobAlarmId).IsNull();
    }

    [Test]
    public async Task RefreshAllAsync_Per_Type_Failure_Degrades_Gracefully()
    {
        // One API fetch failure shouldn't take the others down.
        var routeApi = new ThrowingRouteApi();
        var waypointApi = new FakeWaypointApi();
        waypointApi.Waypoints.Add(new SignalkWaypoint { Id = "w1", Name = "Anchorage" });

        var store = new ResourceStore(
            routeApi, waypointApi, new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        await store.RefreshAllAsync();

        // Routes API threw -> route cache stays empty (no crash).
        await Assert.That(store.Routes.Count).IsEqualTo(0);
        // Waypoint API succeeded -> waypoint cache populated.
        await Assert.That(store.Waypoints.Count).IsEqualTo(1);
        await Assert.That(store.IsLoaded).IsTrue();
    }

    [Test]
    public async Task Routes_Snapshot_Is_Reused_Across_Reads_Until_Mutation()
    {
        // The Routes / Waypoints / Notes / Regions snapshots
        // are cached and only rebuilt when the underlying dictionary
        // mutates. A handler that hits Routes twice in a row (e.g. a
        // HUD that reads Count and then iterates) gets the same list
        // reference. After a delta lands, the next read rebuilds.
        var store = new ResourceStore(
            new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

        var doc = """{"name":"Berlin","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[13.4,52.5],[13.5,52.6]]}}}""";
        store.HandleResourceDelta("routes", "r1", JsonDocument.Parse(doc).RootElement);

        var first = store.Routes;
        var second = store.Routes;
        await Assert.That(ReferenceEquals(first, second)).IsTrue();

        // Add another route - next Routes read must be a fresh list.
        store.HandleResourceDelta("routes", "r2", JsonDocument.Parse(doc).RootElement);
        var third = store.Routes;
        await Assert.That(ReferenceEquals(first, third)).IsFalse();
        await Assert.That(third.Count).IsEqualTo(2);

        // The previously-handed-out 'first' reference is still safe to
        // iterate - it's the snapshot at its time of read, with the
        // single 'r1' entry. (Validates the contract that cached
        // snapshots are immutable from the consumer's POV.)
        await Assert.That(first.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Routes_Snapshot_Invalidates_On_Delete_Delta()
    {
        // A delete delta also nulls the snapshot
        // cache. Without that, a "removed" route would keep showing
        // up in subsequent Routes reads until the next add/update.
        var routeApi = new FakeRouteApi();
        routeApi.Routes.Add(NewRoute("r1", "Berlin"));

        var store = new ResourceStore(
            routeApi, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        await store.RefreshAllAsync();

        var before = store.Routes;
        await Assert.That(before.Count).IsEqualTo(1);

        store.HandleResourceDelta("routes", "r1", JsonDocument.Parse("null").RootElement);

        var after = store.Routes;
        await Assert.That(ReferenceEquals(before, after)).IsFalse();
        await Assert.That(after.Count).IsEqualTo(0);
    }

    internal static ResourceStore NewStore() => new(
        new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
        NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);

    [Test]
    public async Task Delta_Apply_Adds_Note_With_Position()
    {
        var store = NewStore();
        var doc = """{"title":"Reef","description":"shallow","position":{"latitude":24.7,"longitude":-81.1}}""";
        store.HandleResourceDelta("notes", "n1", JsonDocument.Parse(doc).RootElement);

        await Assert.That(store.Notes.Count).IsEqualTo(1);
        await Assert.That(store.Notes[0].Id).IsEqualTo("n1");
    }

    [Test]
    public async Task Delta_Apply_Skips_Note_Without_Position()
    {
        var store = NewStore();
        store.HandleResourceDelta("notes", "n1",
            JsonDocument.Parse("""{"title":"Region note","region":"r1"}""").RootElement);

        await Assert.That(store.Notes.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Delta_Apply_Region_Fills_LatLon_OuterRings()
    {
        var store = NewStore();
        var doc = """{"name":"Kelp","feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]]}}}""";
        store.HandleResourceDelta("regions", "g1", JsonDocument.Parse(doc).RootElement);

        await Assert.That(store.Regions.Count).IsEqualTo(1);
        await Assert.That(store.Regions[0].OuterRings[0][0][0]).IsEqualTo(47.4);
        await Assert.That(store.Regions[0].OuterRings[0][0][1]).IsEqualTo(8.5);
    }

    [Test]
    [Arguments("""{"name":"Kelp v2","feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[8.5,47.4],[8.6,47.4],[null,47.5],[8.5,47.5],[8.5,47.4]]]}}}""")]
    [Arguments("""{"name":"Kelp v2"}""")]
    [Arguments("""{"name":"Kelp v2","feature":5}""")]
    public async Task Delta_Region_WithoutAValidOutline_TakesThePlaceOfTheVersionBefore(string update)
    {
        // The alarm must not go on by an outline the server no longer has.
        var store = NewStore();
        var good = """{"name":"Kelp","feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]]}}}""";
        store.HandleResourceDelta("regions", "g1", JsonDocument.Parse(good).RootElement);
        var changed = new List<string>();
        store.OnRegionChanged += changed.Add;

        store.HandleResourceDelta("regions", "g1", JsonDocument.Parse(update).RootElement);

        await Assert.That(store.Regions.Single().Name).IsEqualTo("Kelp v2");
        await Assert.That(store.Regions[0].OuterRings.Count).IsEqualTo(0);
        await Assert.That(changed).IsEquivalentTo(new[] { "g1" });
    }

    [Test]
    public async Task Delta_ForAFieldOfARegion_IsNoRegion_ButOneWithADotInItsIdIs()
    {
        var store = NewStore();

        store.HandleResourceDelta("regions", "g1.name", JsonDocument.Parse("\"Kelp\"").RootElement);
        store.HandleResourceDelta("regions", "g1.feature", JsonDocument.Parse("""{"geometry":{}}""").RootElement);
        await Assert.That(store.Regions.Count).IsEqualTo(0);

        store.HandleResourceDelta("regions", "g.2", JsonDocument.Parse("""{"name":"Kelp","feature":{}}""").RootElement);
        await Assert.That(store.Regions.Single().Id).IsEqualTo("g.2");
    }

    [Test]
    [Arguments("name", "\"Rocks\"", "Rocks", false, 1)]
    [Arguments("name", "null", null, false, 1)]
    [Arguments("isHazard", "true", "Kelp", true, 1)]
    [Arguments("feature.properties.isHazard", "true", "Kelp", true, 1)]
    [Arguments("feature.properties", """{"isHazard":true,"position":{}}""", "Kelp", true, 1)]
    [Arguments("feature.geometry", "null", "Kelp", false, 0)]
    [Arguments("Feature.Geometry.Coordinates", "[[[8.5,47.4],[8.6,47.4],[8.6,47.9],[8.5,47.4]]]", "Kelp", false, 1)]
    public async Task Delta_ForAFieldOfARegionThatIsHere_ChangesOnlyThat(
        string field, string value, string? name, bool isHazard, int outlines)
    {
        var store = NewStore();
        store.HandleResourceDelta("regions", "g.1", Kelp());

        store.HandleResourceDelta("regions", "g.1." + field, JsonDocument.Parse(value).RootElement);

        var region = store.Regions.Single();
        await Assert.That((region.Id, region.Name, region.IsHazard, region.OuterRings.Count))
            .IsEqualTo(("g.1", name, isHazard, outlines));
        if (outlines > 0) await Assert.That(region.OuterRings[0][2][0]).IsEqualTo(value.Contains("47.9") ? 47.9 : 47.5);
        await Assert.That(region.Stored!.Value.GetProperty("keep").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task Delta_ForAFieldWhileTheListsAreRead_GoesOverWhatTheyBring()
    {
        // The region changed on the server while the socket was down.
        var body = "{\"g1\":" + Kelp().GetRawText() + "}";
        var answer = Task.CompletedTask;
        var http = ApiTestHelpers.JsonClient(_ => body);
        var routes = new FakeRouteApi { LoadHook = () => answer };
        var store = new ResourceStore(routes, new FakeWaypointApi(), new FakeNoteApi(),
            new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        await store.RefreshAllAsync();

        body = body.Replace("47.5", "47.9");
        var gate = new TaskCompletionSource();
        answer = gate.Task;
        var refresh = store.RefreshAllAsync();
        store.HandleResourceDelta("regions", "g1.name", JsonDocument.Parse("\"Reef\"").RootElement);
        store.HandleResourceDelta("regions", "g1.name", JsonDocument.Parse("\"Rocks\"").RootElement);
        store.HandleResourceDelta("regions", "g1.isHazard", JsonDocument.Parse("true").RootElement);
        gate.SetResult();
        await refresh;

        var region = store.Regions.Single();
        await Assert.That((region.Name, region.IsHazard, region.OuterRings[0][2][0])).IsEqualTo(("Rocks", true, 47.9));
    }

    private static JsonElement Kelp() => JsonDocument.Parse(
        """{"name":"Kelp","keep":1,"feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]]}}}""").RootElement;

    [Test]
    public async Task Refresh_WithTextThatIsNoUnicode_StillRefreshesTheOthers()
    {
        // The second refresh compares the region with itself.
        var body = """{"g1":{"name":"\ud800"},"g2":{"name":"Gone since"}}""";
        var http = ApiTestHelpers.JsonClient(_ => body);
        var store = new ResourceStore(new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(),
            new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        await store.RefreshAllAsync();

        body = """{"g1":{"name":"\ud800"},"g3":{"name":"New"}}""";
        await store.RefreshAllAsync();

        await Assert.That(string.Join(",", store.Regions.Select(r => r.Id).Order())).IsEqualTo("g1,g3");
    }

    [Test]
    public async Task Refresh_ThatFails_KeepsTheRegions()
    {
        // An outage must not take the hazard areas off the chart.
        bool isDown = false;
        var body = """{"g1":{"name":"Kelp","isHazard":true,"feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]]}}}}""";
        var http = ApiTestHelpers.MockClient(_ => isDown
            ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        var store = new ResourceStore(new FakeRouteApi(), new FakeWaypointApi(), new FakeNoteApi(),
            new RegionApi(http, ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        await store.RefreshAllAsync();

        isDown = true;
        await store.RefreshAllAsync();

        await Assert.That(store.Regions.Single().OuterRings.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("routes")]
    [Arguments("waypoints")]
    [Arguments("notes")]
    public async Task Delta_NonObjectPayload_IsSkipped(string type)
    {
        // A payload that can't deserialise is logged and dropped,
        // never thrown into the dispatcher.
        var store = NewStore();

        store.HandleResourceDelta(type, "x1", JsonDocument.Parse("42").RootElement);

        await Assert.That(store.Routes.Count + store.Waypoints.Count + store.Notes.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ReadOnceAsync_OfATypeThereIsNot_Throws()
    {
        await using var store = new ResourceServer().Store;
        await Assert.That(() => store.ReadOnceAsync("charts")).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task A_List_That_Failed_Is_Waited_For_Only_While_It_Is_Read_Again()
    {
        var api = new FakeRouteApi { LoadHook = () => throw new HttpRequestException("down") };
        api.Routes.Add(NewRoute("r1", "Berlin"));
        await using var store = new ResourceStore(
            api, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        await store.RefreshAllAsync();
        await Assert.That(store.ReadOnceAsync("routes").IsCompleted).IsTrue();

        var answer = new TaskCompletionSource();
        api.LoadHook = () => answer.Task;
        var again = store.RefreshAllAsync();
        var read = store.ReadOnceAsync("routes");
        await Assert.That(read.IsCompleted).IsFalse();
        answer.SetResult();
        await read;

        await Assert.That(store.GetRoute("r1")).IsNotNull();
        await again;
    }

    // --- Helpers ------------------------------------------------------

    private static SignalkRoute NewRoute(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Feature = new GeoJsonFeature
        {
            Type = "Feature",
            Geometry = new GeoJsonGeometry
            {
                Type = "LineString",
                Coordinates = JsonDocument.Parse("[[13.4,52.5],[13.5,52.6]]").RootElement,
            },
        },
    };
}
