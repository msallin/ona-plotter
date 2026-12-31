using OnaPlotter.Utilities;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Round trip of every in-place resource edit: read the resource as the
/// server serves it (fields of other clients, spec fields OnaPlotter does
/// not model, resources-fs's own <c>timestamp</c> / <c>$source</c>), edit
/// it through the API, check the PUT. Signal K replaces the whole resource
/// on PUT, so whatever the PUT leaves out is deleted on the server.
/// </summary>
public class ResourceUpdatePreservationTests
{
    /// <summary>Serves <paramref name="listJson"/> to every GET and keeps
    /// the body of the last PUT.</summary>
    private sealed class Server
    {
        public string? PutBody { get; private set; }
        public HttpClient Http { get; }

        public Server(string listJson)
        {
            Http = ApiTestHelpers.MockClient(req =>
            {
                if (req.Method == HttpMethod.Put)
                {
                    PutBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(listJson, System.Text.Encoding.UTF8, "application/json"),
                };
            });
        }

        public JsonElement Put => JsonDocument.Parse(PutBody!).RootElement;
    }

    // --- Waypoints ----------------------------------------------------

    // A waypoint another client created: spec top-level description and
    // type, a feature id, an elevation, its own properties, plus what
    // resources-fs adds on every read.
    private const string ForeignWaypoint = """
        { "wp1": {
            "name": "Anchorage", "description": "Sand, 6 m", "type": "PoI",
            "feature": { "type": "Feature", "id": "f-1",
              "geometry": { "type": "Point", "coordinates": [8.5, 47.4, 2.5] },
              "properties": { "skIcon": "anchor", "createdAt": "2025-05-01T08:00:00Z" } },
            "timestamp": "2025-06-02T10:00:00.000Z", "$source": "resources-provider" } }
        """;

    private static async Task<(WaypointApi api, Server server, SignalkWaypoint wp)> LoadWaypoint(string json)
    {
        var server = new Server(json);
        var api = new WaypointApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<WaypointApi>.Instance);
        var wp = (await api.GetAllAsync()).Single();
        return (api, server, wp);
    }

    [Test]
    public async Task Waypoint_TopLevelDescription_IsReadAsTheDescription()
    {
        // The spec's place for it; a rename that starts from a blank
        // description would wipe it.
        var (_, _, wp) = await LoadWaypoint(ForeignWaypoint);
        await Assert.That(wp.Description).IsEqualTo("Sand, 6 m");
    }

    [Test]
    public async Task Waypoint_Rename_KeepsEveryOtherField()
    {
        var (api, server, wp) = await LoadWaypoint(ForeignWaypoint);

        var r = await api.UpdateAsync(wp, "Bay", null);

        await Assert.That(r.Success).IsTrue();
        var put = server.Put;
        await Assert.That(put.GetProperty("name").GetString()).IsEqualTo("Bay");
        await Assert.That(put.GetProperty("description").GetString()).IsEqualTo("Sand, 6 m");
        await Assert.That(put.GetProperty("type").GetString()).IsEqualTo("PoI");
        var feature = put.GetProperty("feature");
        await Assert.That(feature.GetProperty("id").GetString()).IsEqualTo("f-1");
        await Assert.That(feature.GetProperty("geometry").GetProperty("coordinates").GetRawText()).IsEqualTo("[8.5,47.4,2.5]");
        var props = feature.GetProperty("properties");
        await Assert.That(props.GetProperty("name").GetString()).IsEqualTo("Bay");
        await Assert.That(props.TryGetProperty("description", out _)).IsFalse();
        await Assert.That(props.GetProperty("skIcon").GetString()).IsEqualTo("anchor");
        await Assert.That(props.GetProperty("createdAt").GetString()).IsEqualTo("2025-05-01T08:00:00Z");
        await Assert.That(put.TryGetProperty("timestamp", out _)).IsFalse();
        await Assert.That(put.TryGetProperty("$source", out _)).IsFalse();
    }

    [Test]
    public async Task Waypoint_NewDescription_UpdatesBothCopies()
    {
        // Other clients read the top level, OnaPlotter writes properties:
        // an edit that changed only one would show two descriptions.
        var (api, server, wp) = await LoadWaypoint(ForeignWaypoint);

        await api.UpdateAsync(wp, "Anchorage", "Mud, 4 m");

        await Assert.That(server.Put.GetProperty("description").GetString()).IsEqualTo("Mud, 4 m");
        await Assert.That(server.Put.GetProperty("feature").GetProperty("properties").GetProperty("description").GetString())
            .IsEqualTo("Mud, 4 m");
    }

    [Test]
    public async Task Waypoint_ClearedDescription_ClearsBothCopies()
    {
        var (api, server, wp) = await LoadWaypoint(ForeignWaypoint);

        await api.UpdateAsync(wp, "Anchorage", "");

        await Assert.That(server.Put.GetProperty("description").GetString()).IsEqualTo("");
        await Assert.That(server.Put.GetProperty("feature").GetProperty("properties").GetProperty("description").GetString())
            .IsEqualTo("");
        await Assert.That(wp.Description).IsEqualTo("Sand, 6 m");
    }

    [Test]
    public async Task Waypoint_TopLevelDescription_WinsOverThePropertiesCopy()
    {
        // OnaPlotter wrote "Sand" to both copies; a spec client then edited
        // the top level and PUT back the properties it loaded. The top
        // level is the newer text, and a rename must carry it, not revert it.
        var (api, server, wp) = await LoadWaypoint("""
            { "wp1": { "name": "Bay", "description": "Mud since the storm", "feature": { "type": "Feature",
                "geometry": { "type": "Point", "coordinates": [8.5, 47.4] },
                "properties": { "name": "Bay", "description": "Sand" } } } }
            """);
        await Assert.That(wp.Description).IsEqualTo("Mud since the storm");

        await api.UpdateAsync(wp, "North bay", null);

        await Assert.That(server.Put.GetProperty("description").GetString()).IsEqualTo("Mud since the storm");
    }

    [Test]
    public async Task Waypoint_PropertiesDescription_FillsInForAnEmptyTopLevel()
    {
        var (_, _, wp) = await LoadWaypoint("""
            { "wp1": { "description": "", "feature": { "type": "Feature",
                "geometry": { "type": "Point", "coordinates": [8.5, 47.4] },
                "properties": { "description": "ona" } } } }
            """);
        await Assert.That(wp.Description).IsEqualTo("ona");
    }

    [Test]
    public async Task Waypoint_UnreadableCreatedAt_GoesBackAsStored()
    {
        // Another client's epoch-ms number: OnaPlotter reads no instant
        // from it, and must not delete it either.
        var (api, server, wp) = await LoadWaypoint("""
            { "wp1": { "name": "A", "createdAt": 1735732800000,
                "feature": { "type": "Feature", "geometry": { "type": "Point", "coordinates": [8.5, 47.4] },
                  "properties": { "createdAt": "yesterday" } } } }
            """);
        await Assert.That(wp.CreatedAt).IsNull();

        await api.UpdateAsync(wp, "B", null);

        await Assert.That(server.Put.GetProperty("createdAt").GetRawText()).IsEqualTo("1735732800000");
        await Assert.That(server.Put.GetProperty("feature").GetProperty("properties").GetProperty("createdAt").GetString())
            .IsEqualTo("yesterday");
    }

    [Test]
    public async Task Waypoint_CreatedAtFromProperties_IsNotCopiedToTheTopLevel()
    {
        var (api, server, wp) = await LoadWaypoint("""
            { "wp1": { "name": "A", "feature": { "type": "Feature",
                "geometry": { "type": "Point", "coordinates": [8.5, 47.4] },
                "properties": { "createdAt": "2025-05-01T08:00:00Z" } } } }
            """);

        await api.UpdateAsync(wp, "B", null);

        await Assert.That(server.Put.TryGetProperty("createdAt", out _)).IsFalse();
    }

    [Test]
    public async Task Waypoint_BuiltByTheApp_GetsItsPoint()
    {
        // No stored JSON and no geometry: the edit writes the position.
        var server = new Server("{}");
        var api = new WaypointApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<WaypointApi>.Instance);
        var wp = new SignalkWaypoint { Id = "wp1", Name = "MOB", Latitude = 47.4, Longitude = 8.5 };

        await api.UpdateMobAsync(wp, "MOB", null, isActive: false, mobAlarmId: "n-1");

        var geometry = server.Put.GetProperty("feature").GetProperty("geometry");
        await Assert.That(geometry.GetProperty("coordinates").GetRawText()).IsEqualTo("[8.5,47.4]");
        await Assert.That(server.Put.GetProperty("feature").GetProperty("type").GetString()).IsEqualTo("Feature");
    }

    [Test]
    public async Task Waypoint_TextEdit_KeepsTheMobFlags()
    {
        // The text edit writes no MOB keys; the stored ones stay.
        var (api, server, wp) = await LoadWaypoint("""
            { "wp1": { "name": "MOB 14:02", "createdAt": "2025-06-01T14:02:00.000Z",
                "feature": { "type": "Feature",
                  "geometry": { "type": "Point", "coordinates": [8.5, 47.4] },
                  "properties": { "name": "MOB 14:02", "description": "", "isMob": true, "isActive": true, "mobAlarmId": "n-1" } } } }
            """);

        await api.UpdateAsync(wp, "MOB 14:02", "Crew: Anna");

        var props = server.Put.GetProperty("feature").GetProperty("properties");
        await Assert.That(props.GetProperty("isMob").GetBoolean()).IsTrue();
        await Assert.That(props.GetProperty("isActive").GetBoolean()).IsTrue();
        await Assert.That(props.GetProperty("mobAlarmId").GetString()).IsEqualTo("n-1");
        await Assert.That(server.Put.GetProperty("createdAt").GetString()).IsEqualTo("2025-06-01T14:02:00.000Z");
    }

    [Test]
    public async Task Waypoint_NullMobArgument_KeepsTheStoredValue()
    {
        // isActive written, mobAlarmId not given: the stored id stays.
        var (api, server, wp) = await LoadWaypoint("""
            { "wp1": { "name": "MOB",
                "feature": { "type": "Feature",
                  "geometry": { "type": "Point", "coordinates": [8.5, 47.4] },
                  "properties": { "isMob": true, "isActive": true, "mobAlarmId": "n-1" } } } }
            """);

        await api.UpdateMobAsync(wp, "MOB", null, isActive: false, mobAlarmId: null);

        var props = server.Put.GetProperty("feature").GetProperty("properties");
        await Assert.That(props.GetProperty("isActive").GetBoolean()).IsFalse();
        await Assert.That(props.GetProperty("mobAlarmId").GetString()).IsEqualTo("n-1");
    }

    [Test]
    public async Task Waypoint_FromAWebSocketDelta_KeepsItsFieldsToo()
    {
        // The store's copy came from a delta whose frame document is gone
        // by the time the helm edits.
        var waypoints = new OnaPlotter.Tests.Services.Resources.FakeWaypointApi();
        var store = new OnaPlotter.Services.Resources.ResourceStore(
            new OnaPlotter.Tests.FakeRouteApi(), waypoints,
            new OnaPlotter.Tests.Services.Resources.FakeNoteApi(), new OnaPlotter.Tests.Services.Resources.FakeRegionApi(),
            new FakeSignalkClient(),
            NullLogger<OnaPlotter.Services.Resources.ResourceStore>.Instance, TestClock.New());
        using (var frame = JsonDocument.Parse("""
            { "name": "Anchorage", "type": "PoI", "feature": { "type": "Feature",
              "geometry": { "type": "Point", "coordinates": [8.5, 47.4] }, "properties": { "skIcon": "anchor" } } }
            """))
        {
            store.HandleResourceDelta("waypoints", "wp1", frame.RootElement);
        }
        var server = new Server("{}");
        var api = new WaypointApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<WaypointApi>.Instance);

        await api.UpdateAsync(store.GetWaypoint("wp1")!, "Bay", null);

        await Assert.That(server.Put.GetProperty("type").GetString()).IsEqualTo("PoI");
        await Assert.That(server.Put.GetProperty("feature").GetProperty("properties").GetProperty("skIcon").GetString())
            .IsEqualTo("anchor");
    }

    [Test]
    public async Task Waypoint_MobDeactivate_WritesTheNewFlag_KeepsTheRest()
    {
        var (api, server, wp) = await LoadWaypoint("""
            { "wp1": { "name": "MOB 14:02",
                "feature": { "type": "Feature",
                  "geometry": { "type": "Point", "coordinates": [8.5, 47.4] },
                  "properties": { "isMob": true, "isActive": true, "mobAlarmId": "n-1", "crew": "Anna" } } } }
            """);

        await api.UpdateMobAsync(wp, wp.Name!, wp.Description, isActive: false, mobAlarmId: wp.MobAlarmId);

        var props = server.Put.GetProperty("feature").GetProperty("properties");
        await Assert.That(props.GetProperty("isActive").GetBoolean()).IsFalse();
        await Assert.That(props.GetProperty("crew").GetString()).IsEqualTo("Anna");
    }

    // --- Notes --------------------------------------------------------

    [Test]
    public async Task Note_Rename_KeepsEveryOtherField()
    {
        var server = new Server("""
            { "n1": {
                "title": "Fuel", "description": "Diesel", "mimeType": "text/plain", "url": "https://example.org/fuel",
                "position": { "latitude": 47.4, "longitude": 8.5, "altitude": 1.5 },
                "properties": { "rating": 4 }, "createdAt": "2025-05-01T08:00:00.000Z",
                "timestamp": "2025-06-02T10:00:00.000Z", "$source": "resources-provider" } }
            """);
        var api = new NoteApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<NoteApi>.Instance);
        var note = (await api.GetAllAsync()).Single();

        await api.UpdateAsync(note, "Fuel dock", null);

        var put = server.Put;
        await Assert.That(put.GetProperty("title").GetString()).IsEqualTo("Fuel dock");
        await Assert.That(put.GetProperty("description").GetString()).IsEqualTo("Diesel");
        await Assert.That(put.GetProperty("mimeType").GetString()).IsEqualTo("text/plain");
        await Assert.That(put.GetProperty("url").GetString()).IsEqualTo("https://example.org/fuel");
        await Assert.That(put.GetProperty("position").GetProperty("altitude").GetDouble()).IsEqualTo(1.5);
        await Assert.That(put.GetProperty("properties").GetProperty("rating").GetInt32()).IsEqualTo(4);
        await Assert.That(put.GetProperty("createdAt").GetString()).IsEqualTo("2025-05-01T08:00:00.000Z");
        await Assert.That(put.TryGetProperty("timestamp", out _)).IsFalse();
        await Assert.That(put.TryGetProperty("$source", out _)).IsFalse();
    }

    [Test]
    public async Task Note_WithoutCreatedAt_WritesNone()
    {
        var server = new Server("""{ "n1": { "title": "Fuel", "position": { "latitude": 47.4, "longitude": 8.5 } } }""");
        var api = new NoteApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<NoteApi>.Instance);
        var note = (await api.GetAllAsync()).Single();

        await api.UpdateAsync(note, "Fuel dock", null);

        await Assert.That(server.Put.TryGetProperty("createdAt", out _)).IsFalse();
    }

    // --- Routes -------------------------------------------------------

    private const string ForeignRoute = """
        { "r1": {
            "name": "Passage", "description": "Via the north channel", "distance": 1000,
            "start": "/resources/waypoints/a", "end": "/resources/waypoints/b",
            "feature": { "type": "Feature", "id": "f-2",
              "geometry": { "type": "LineString", "coordinates": [[8.0, 47.0], [9.0, 48.0]], "bbox": [8, 47, 9, 48] },
              "properties": { "color": "#ff0000", "coordinatesMeta": [
                { "name": "A", "href": "/resources/waypoints/a", "eta": "x" }, { "name": "B", "description": "old" } ] } },
            "timestamp": "2025-06-02T10:00:00.000Z", "$source": "resources-provider" } }
        """;

    private static async Task<(RouteApi api, Server server, SignalkRoute route)> LoadRoute()
    {
        var server = new Server(ForeignRoute);
        var api = new RouteApi(server.Http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        var route = (await api.GetAllAsync()).Single();
        return (api, server, route);
    }

    /// <summary>What an edit of <paramref name="route"/> to these points
    /// writes.</summary>
    private static RouteChanges MovedTo(SignalkRoute route, double[][] coords, IReadOnlyList<RoutePointMeta?>? pointMeta = null) =>
        new(coords, pointMeta, [route.Feature!.Geometry!.Coordinates.ToLineString()]);

    [Test]
    public async Task Route_Edit_KeepsFieldsItDoesNotWrite_ReplacesTheShape()
    {
        var (api, server, route) = await LoadRoute();

        await api.UpdateAsync(route, MovedTo(route, [[47.0, 8.0], [47.5, 8.5], [48.0, 9.0]]));

        var put = server.Put;
        await Assert.That(put.GetProperty("description").GetString()).IsEqualTo("Via the north channel");
        var feature = put.GetProperty("feature");
        await Assert.That(feature.GetProperty("id").GetString()).IsEqualTo("f-2");
        await Assert.That(feature.GetProperty("properties").GetProperty("color").GetString()).IsEqualTo("#ff0000");
        await Assert.That(feature.GetProperty("properties").GetProperty("coordinatesMeta").GetArrayLength()).IsEqualTo(3);
        var geometry = feature.GetProperty("geometry");
        await Assert.That(geometry.GetProperty("coordinates").GetArrayLength()).IsEqualTo(3);
        await Assert.That(geometry.TryGetProperty("bbox", out _)).IsFalse();
        // Metres along the three points.
        await Assert.That(put.GetProperty("distance").GetDouble()).IsBetween(130_000, 140_000);
        await Assert.That(put.TryGetProperty("timestamp", out _)).IsFalse();
    }

    [Test]
    public async Task Route_Edit_KeepsEachPointsOwnFields()
    {
        // Plain name / description meta, as a restored draft carries it:
        // the stored entries are found by position, on the version saved
        // over, and stay.
        var (api, server, route) = await LoadRoute();

        await api.UpdateAsync(route, MovedTo(route, [[47.0, 8.0], [48.0, 9.0]],
            [new RoutePointMeta("Mine", null), new RoutePointMeta("Mine too", null)]));

        var entries = server.Put.GetProperty("feature").GetProperty("properties").GetProperty("coordinatesMeta");
        await Assert.That(entries[0].GetProperty("href").GetString()).IsEqualTo("/resources/waypoints/a");
        await Assert.That(entries[0].GetProperty("eta").GetString()).IsEqualTo("x");
        await Assert.That(entries[0].GetProperty("name").GetString()).IsEqualTo("A");
        await Assert.That(entries[1].GetProperty("name").GetString()).IsEqualTo("B");
        await Assert.That(entries[1].GetProperty("description").GetString()).IsEqualTo("old");
    }

    [Test]
    public async Task Route_MovedPoint_DropsItsStoredEntry()
    {
        // A waypoint reference for the old spot would be wrong at the new one.
        var (api, server, route) = await LoadRoute();

        await api.UpdateAsync(route, MovedTo(route, [[47.2, 8.2], [48.0, 9.0]],
            [new RoutePointMeta("A", null), new RoutePointMeta("B", "old")]));

        var entries = server.Put.GetProperty("feature").GetProperty("properties").GetProperty("coordinatesMeta");
        await Assert.That(entries[0].TryGetProperty("href", out _)).IsFalse();
        await Assert.That(entries[0].GetProperty("name").GetString()).IsEqualTo("A");
        await Assert.That(entries[1].GetProperty("description").GetString()).IsEqualTo("old");
    }

    [Test]
    public async Task Route_UnmovedEnds_KeepStartAndEnd()
    {
        var (api, server, route) = await LoadRoute();

        await api.UpdateAsync(route, MovedTo(route, [[47.0, 8.0], [47.5, 8.2], [48.0, 9.0]]));

        await Assert.That(server.Put.GetProperty("start").GetString()).IsEqualTo("/resources/waypoints/a");
        await Assert.That(server.Put.GetProperty("end").GetString()).IsEqualTo("/resources/waypoints/b");
    }

    // start / end name the waypoints at the ends; a moved end is no longer at
    // that waypoint, whichever way it moved.
    [Test]
    [Arguments(47.0, 8.0, 48.5, 9.5, true, false)]
    [Arguments(47.0, 8.0, 48.5, 9.0, true, false)]
    [Arguments(47.0, 8.0, 48.0, 9.5, true, false)]
    [Arguments(47.2, 8.0, 48.0, 9.0, false, true)]
    [Arguments(47.0, 8.2, 48.0, 9.0, false, true)]
    public async Task Route_MovedEnd_DropsItsWaypointReference(
        double fromLat, double fromLon, double toLat, double toLon, bool start, bool end)
    {
        var (api, server, route) = await LoadRoute();

        await api.UpdateAsync(route, MovedTo(route, [[fromLat, fromLon], [toLat, toLon]]));

        await Assert.That(server.Put.TryGetProperty("start", out _)).IsEqualTo(start);
        await Assert.That(server.Put.TryGetProperty("end", out _)).IsEqualTo(end);
    }

    [Test]
    [Arguments("[8.0, null], [8.5, 47.5], [9.0, 48.0]", false, true)]
    [Arguments("[8.0, 47.0], [8.5, 47.5], [9.0, 120.0]", true, false)]
    public async Task Route_EndThatCannotBeRead_DropsItsWaypointReference(string coordinates, bool start, bool end)
    {
        // The edit leaves the point out, so the route ends at another one.
        var server = new Server(ForeignRoute.Replace("[8.0, 47.0], [9.0, 48.0]", coordinates));
        var api = new RouteApi(server.Http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        var route = (await api.GetAllAsync()).Single();

        await api.UpdateAsync(route, MovedTo(route, route.Feature!.Geometry!.Coordinates.ToLineString()));

        await Assert.That(server.Put.TryGetProperty("start", out _)).IsEqualTo(start);
        await Assert.That(server.Put.TryGetProperty("end", out _)).IsEqualTo(end);
    }

    [Test]
    public async Task Route_Reversed_DropsBothReferences()
    {
        var (api, server, route) = await LoadRoute();

        await api.UpdateAsync(route, MovedTo(route, [[48.0, 9.0], [47.0, 8.0]]));

        await Assert.That(server.Put.TryGetProperty("start", out _)).IsFalse();
        await Assert.That(server.Put.TryGetProperty("end", out _)).IsFalse();
    }

    [Test]
    public async Task Route_Rename_LeavesItsShapeAlone()
    {
        var (api, server, route) = await LoadRoute();

        await api.UpdateAsync(route, new RouteChanges(null, null, [], "North passage"));

        var put = server.Put;
        await Assert.That(put.GetProperty("name").GetString()).IsEqualTo("North passage");
        await Assert.That(put.GetProperty("distance").GetDouble()).IsEqualTo(1000.0);
        await Assert.That(put.GetProperty("start").GetString()).IsEqualTo("/resources/waypoints/a");
        await Assert.That(put.GetProperty("end").GetString()).IsEqualTo("/resources/waypoints/b");
        await Assert.That(put.GetProperty("feature").GetProperty("geometry").GetProperty("coordinates")[1][0].GetDouble()).IsEqualTo(9.0);
    }

    // --- Regions ------------------------------------------------------

    [Test]
    public async Task Region_Edit_KeepsFieldsItDoesNotWrite()
    {
        var server = new Server("""
            { "g1": {
                "name": "Reef", "description": "Rocks", "isHazard": true,
                "createdAt": "2025-05-01T08:00:00.000Z", "centerLat": 47.41, "centerLon": 8.505, "radiusMeters": 250,
                "source": "chart survey",
                "feature": { "type": "Feature", "id": "f-3",
                  "geometry": { "type": "Polygon", "coordinates": [[[8.5, 47.4], [8.51, 47.41], [8.5, 47.42], [8.5, 47.4]]] },
                  "properties": { "fill": "#00ff00" } },
                "timestamp": "2025-06-02T10:00:00.000Z", "$source": "resources-provider" } }
            """);
        var api = new RegionApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<RegionApi>.Instance);
        var region = (await api.GetAllAsync()).Single();

        await api.UpdatePolygonAsync(region, new RegionEdit(null, [], "Reef north", IsHazard: true));

        var put = server.Put;
        await Assert.That(put.GetProperty("name").GetString()).IsEqualTo("Reef north");
        await Assert.That(put.GetProperty("description").GetString()).IsEqualTo("Rocks");
        await Assert.That(put.GetProperty("source").GetString()).IsEqualTo("chart survey");
        await Assert.That(put.GetProperty("createdAt").GetString()).IsEqualTo("2025-05-01T08:00:00.000Z");
        await Assert.That(put.GetProperty("centerLat").GetDouble()).IsEqualTo(47.41);
        await Assert.That(put.GetProperty("radiusMeters").GetDouble()).IsEqualTo(250.0);
        var feature = put.GetProperty("feature");
        await Assert.That(feature.GetProperty("id").GetString()).IsEqualTo("f-3");
        await Assert.That(feature.GetProperty("properties").GetProperty("fill").GetString()).IsEqualTo("#00ff00");
        await Assert.That(feature.GetProperty("properties").GetProperty("isHazard").GetBoolean()).IsTrue();
        await Assert.That(put.TryGetProperty("$source", out _)).IsFalse();
    }

    [Test]
    public async Task Region_MovedVertex_IsNoLongerACircle()
    {
        var server = new Server("""
            { "g1": { "name": "Reef", "centerLat": 47.41, "centerLon": 8.505, "radiusMeters": 250,
                "createdAt": "2025-05-01T08:00:00.000Z",
                "feature": { "type": "Feature",
                  "geometry": { "type": "Polygon", "coordinates": [[[8.5, 47.4], [8.51, 47.41], [8.5, 47.42], [8.5, 47.4]]] } } } }
            """);
        var api = new RegionApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<RegionApi>.Instance);
        var region = (await api.GetAllAsync()).Single();

        await api.UpdatePolygonAsync(region, new RegionEdit([[47.40, 8.50], [47.41, 8.52], [47.42, 8.50]], region.OuterRings));

        foreach (var key in new[] { "centerLat", "centerLon", "radiusMeters" })
            await Assert.That(server.Put.TryGetProperty(key, out _)).IsFalse();
        await Assert.That(server.Put.GetProperty("createdAt").GetString()).IsEqualTo("2025-05-01T08:00:00.000Z");
    }

    [Test]
    public async Task Region_WithoutCreatedAtOrCircle_WritesNone()
    {
        // A freeform region another client drew: no null placeholders.
        var server = new Server("""
            { "g1": { "name": "Reef",
                "feature": { "type": "Feature",
                  "geometry": { "type": "Polygon", "coordinates": [[[8.5, 47.4], [8.51, 47.41], [8.5, 47.42], [8.5, 47.4]]] } } } }
            """);
        var api = new RegionApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<RegionApi>.Instance);
        var region = (await api.GetAllAsync()).Single();

        await api.UpdatePolygonAsync(region, new RegionEdit([[47.40, 8.50], [47.41, 8.51], [47.42, 8.50]], region.OuterRings));

        foreach (var key in new[] { "createdAt", "centerLat", "centerLon", "radiusMeters" })
            await Assert.That(server.Put.TryGetProperty(key, out _)).IsFalse();
    }

    [Test]
    [Arguments("Polygon", "[[[8.5,47.4,3],[8.6,47.4],[8.5,47.5],[8.5,47.4,3]],[[8.51,47.41],[8.52,47.41],[8.51,47.42],[8.51,47.41]]]",
        // Moved: the hole stays, and the altitude of the vertex that stayed.
        "[[[8.5,47.4,3],[8.7,47.4],[8.5,47.5],[8.5,47.4,3]],[[8.51,47.41],[8.52,47.41],[8.51,47.42],[8.51,47.41]]]")]
    [Arguments("MultiPolygon", "[[[[8.5,47.4],[8.6,47.4],[8.5,47.5],[8.5,47.4]],[[8.51,47.41],[8.52,47.41],[8.51,47.42],[8.51,47.41]]],[[[9,48],[9.1,48],[9,48.1],[9,48]]]]",
        // Moved: the first polygon is the one the editor loads; its hole and the others stay.
        "[[[[8.5,47.4],[8.7,47.4],[8.5,47.5],[8.5,47.4]],[[8.51,47.41],[8.52,47.41],[8.51,47.42],[8.51,47.41]]],[[[9,48],[9.1,48],[9,48.1],[9,48]]]]")]
    public async Task Region_Edit_KeepsTheGeometryTheEditorDoesNotOffer(string type, string stored, string moved)
    {
        var server = new Server($$"""
            { "g1": { "name": "Reef", "feature": { "type": "Feature", "geometry": { "type": "{{type}}", "coordinates": {{stored}} } } } }
            """);
        var api = new RegionApi(server.Http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<RegionApi>.Instance);
        var region = (await api.GetAllAsync()).Single();
        JsonElement Geometry() => server.Put.GetProperty("feature").GetProperty("geometry");

        await api.UpdatePolygonAsync(region, new RegionEdit([[47.4, 8.5], [47.4, 8.6], [47.5, 8.5]], region.OuterRings));
        await Assert.That(Geometry().GetProperty("coordinates").GetRawText()).IsEqualTo(stored);

        await api.UpdatePolygonAsync(region, new RegionEdit([[47.4, 8.5], [47.4, 8.7], [47.5, 8.5]], region.OuterRings));
        await Assert.That(Geometry().GetProperty("coordinates").GetRawText()).IsEqualTo(moved);
        await Assert.That(Geometry().GetProperty("type").GetString()).IsEqualTo(type);
    }

    [Test]
    public async Task Route_Edit_KeepsTheAltitudeOfThePointsThatStay()
    {
        var server = new Server("""
            { "r1": { "name": "Passage", "feature": { "type": "Feature",
                "geometry": { "type": "LineString", "coordinates": [[8,47,12.5],["bad"],[8.5,47.5,7],[9,48,3]] } } } }
            """);
        var api = new RouteApi(server.Http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        var route = (await api.GetAllAsync()).Single();

        await api.UpdateAsync(route, MovedTo(route, [[47, 8], [47.6, 8.6], [48, 9]]));

        await Assert.That(server.Put.GetProperty("feature").GetProperty("geometry").GetProperty("coordinates").GetRawText())
            .IsEqualTo("[[8,47,12.5],[8.6,47.6],[9,48,3]]");
    }

    [Test]
    // Out and back past the same spot (8.5, 47.5).
    [Arguments("8 8.5 9 8.5 7", "[1,2,3,4,5]")]
    [Arguments("8 9 8.5 7", "[1,3,4,5]")]
    [Arguments("7 8.5 9 8.5 8", "[5,4,3,2,1]")]
    public async Task Route_Edit_GivesEachVisitOfASpotItsOwnAltitudeAndEntry(string editedLons, string expected)
    {
        var server = new Server("""
            { "r1": { "name": "Passage", "feature": { "type": "Feature",
                "geometry": { "type": "LineString", "coordinates": [[8,47.5,1],[8.5,47.5,2],[9,47.5,3],[8.5,47.5,4],[7,47.5,5]] },
                "properties": { "coordinatesMeta": [{ "x": 1 }, { "x": 2 }, { "x": 3 }, { "x": 4 }, { "x": 5 }] } } } }
            """);
        var api = new RouteApi(server.Http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        var route = (await api.GetAllAsync()).Single();
        double[][] edited = [.. editedLons.Split(' ')
            .Select(lon => new[] { 47.5, double.Parse(lon, System.Globalization.CultureInfo.InvariantCulture) })];

        await api.UpdateAsync(route, MovedTo(route, edited));

        var feature = server.Put.GetProperty("feature");
        var altitudes = feature.GetProperty("geometry").GetProperty("coordinates").EnumerateArray().Select(p => p[2].GetInt32());
        var entries = feature.GetProperty("properties").GetProperty("coordinatesMeta").EnumerateArray()
            .Select(e => e.GetProperty("x").GetInt32());
        await Assert.That($"[{string.Join(',', altitudes)}]").IsEqualTo(expected);
        await Assert.That($"[{string.Join(',', entries)}]").IsEqualTo(expected);
    }

    // The positions of A-B-A read the same in both directions: only the names
    // tell which one the helm has.
    [Test]
    // Reversed.
    [Arguments("Out - Home", "Home - Out", "Home WP2 Out", "[3,2,1]")]
    // Not reversed, and another client renamed a point meanwhile.
    [Arguments("Start - Home", "Out - Home", "Start WP2 Home", "[1,2,3]")]
    // Numbered names belong to the place in the order, not to the point.
    [Arguments("WP1 WP2 WP3", "WP3 WP2 WP1", "WP1 WP2 WP3", "[1,2,3]")]
    [Arguments("- - -", null, "WP1 WP2 WP3", "[1,2,3]")]
    public async Task Route_ThatReadsTheSameBothWays_IsSavedInTheDirectionOfItsNames(
        string stored, string? edited, string names, string order)
    {
        string meta = string.Join(',', stored.Split(' ').Select((name, i) =>
            name == "-" ? $$"""{ "x": {{i + 1}} }""" : $$"""{ "x": {{i + 1}}, "name": "{{name}}" }"""));
        // The first position cannot be read: the edit leaves it out.
        var server = new Server($$"""
            { "r1": { "name": "Passage", "feature": { "type": "Feature",
                "geometry": { "type": "LineString", "coordinates": [["bad"],[8,47,1],[9,48,2],[8,47,3]] },
                "properties": { "coordinatesMeta": [{ "name": "Bad" },{{meta}}] } } } }
            """);
        var api = new RouteApi(server.Http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        var route = (await api.GetAllAsync()).Single();

        await api.UpdateAsync(route, MovedTo(route, [[47, 8], [48, 9], [47, 8]],
            edited?.Split(' ').Select(name => name == "-" ? null : new RoutePointMeta(name, null)).ToArray()));

        var feature = server.Put.GetProperty("feature");
        var altitudes = feature.GetProperty("geometry").GetProperty("coordinates").EnumerateArray().Select(p => p[2].GetInt32());
        var entries = feature.GetProperty("properties").GetProperty("coordinatesMeta").EnumerateArray().ToArray();
        await Assert.That(string.Join(' ', entries.Select(e => e.GetProperty("name").GetString()))).IsEqualTo(names);
        await Assert.That($"[{string.Join(',', altitudes)}]").IsEqualTo(order);
        await Assert.That($"[{string.Join(',', entries.Select(e => e.GetProperty("x").GetInt32()))}]").IsEqualTo(order);
    }

    // The same spot twice in a row is two visits, matched in either direction;
    // where both directions fit as well, and nothing else tells them apart, the
    // order as stored wins.
    [Test]
    [Arguments("A B B C", "A B B C", "0 1 2 3")]
    [Arguments("A B B C", "C B B A", "3 2 1 0")]
    [Arguments("A B A", "A", "0")]
    // Reversed, from a spot that was passed twice.
    [Arguments("A B C A", "A C B A", "3 2 1 0")]
    public async Task StoredPoints_MatchEachVisitOfASpot(string stored, string edited, string indices)
    {
        static double[][] Points(string spots) => [.. spots.Split(' ').Select(spot => new double[] { spot[0], 8 })];

        await Assert.That(string.Join(' ', StoredPoints.Match(Points(stored), Points(edited)))).IsEqualTo(indices);
    }
}
