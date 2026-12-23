using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// Pin the per-DTO content-equality functions used by ResourceStore to
/// dedup Changed events on reconnect-edge reconcile. A regression here
/// (e.g. forgetting to compare a newly-added field) lets a real
/// content change ride through as "unchanged" and the page-side drain
/// silently drops the redraw - the visible symptom is a stale chart
/// after a route edit on another plotter.
/// </summary>
public class ResourceContentEqualityTests
{
    // --- Routes ------------------------------------------------------

    [Test]
    public async Task RouteEquals_Same_Content_Returns_True()
    {
        var a = MakeRoute("r1", "Alpha", "[[0,0],[1,1]]");
        var b = MakeRoute("r1", "Alpha", "[[0,0],[1,1]]");
        await Assert.That(ResourceContentEquality.RouteEquals(a, b)).IsTrue();
    }

    [Test]
    public async Task RouteEquals_Different_Coordinates_Returns_False()
    {
        // Geometry change is the most common diff in the field
        // (helm dragging a waypoint on a route). Must not be missed.
        var a = MakeRoute("r1", "Alpha", "[[0,0],[1,1]]");
        var b = MakeRoute("r1", "Alpha", "[[0,0],[2,2]]");
        await Assert.That(ResourceContentEquality.RouteEquals(a, b)).IsFalse();
    }

    [Test]
    public async Task RouteEquals_Different_Name_Returns_False()
    {
        var a = MakeRoute("r1", "Alpha", "[[0,0]]");
        var b = MakeRoute("r1", "Bravo", "[[0,0]]");
        await Assert.That(ResourceContentEquality.RouteEquals(a, b)).IsFalse();
    }

    [Test]
    public async Task RouteEquals_Different_CoordinatesMeta_Returns_False()
    {
        // Another client renames / re-describes points, same geometry:
        // the update must reach the chart tooltips.
        var a = WithMeta(MakeRoute("r1", "Alpha", "[[0,0],[1,1]]"), """[{"name":"WP1"},{"name":"WP2"}]""");
        var b = WithMeta(MakeRoute("r1", "Alpha", "[[0,0],[1,1]]"), """[{"name":"WP1","description":"x"},{"name":"WP2"}]""");
        await Assert.That(ResourceContentEquality.RouteEquals(a, b)).IsFalse();
    }

    [Test]
    public async Task RouteEquals_CoordinatesMeta_AddedOrRemoved_Returns_False()
    {
        var plain = WithMeta(MakeRoute("r1", "Alpha", "[[0,0],[1,1]]"), null);
        var withMeta = WithMeta(MakeRoute("r1", "Alpha", "[[0,0],[1,1]]"), """[{"name":"WP1"},{"name":"WP2"}]""");
        await Assert.That(ResourceContentEquality.RouteEquals(plain, withMeta)).IsFalse();
        await Assert.That(ResourceContentEquality.RouteEquals(withMeta, plain)).IsFalse();
    }

    [Test]
    public async Task RouteEquals_Same_CoordinatesMeta_Returns_True()
    {
        const string meta = """[{"name":"WP1","description":"a"},{"name":"WP2"}]""";
        var a = WithMeta(MakeRoute("r1", "Alpha", "[[0,0],[1,1]]"), meta);
        var b = WithMeta(MakeRoute("r1", "Alpha", "[[0,0],[1,1]]"), meta);
        await Assert.That(ResourceContentEquality.RouteEquals(a, b)).IsTrue();
    }

    [Test]
    public async Task RouteEquals_NumbersSpeltDifferently_ReturnsTrue()
    {
        // Servers and other clients write the same number as 1.0 or 1.00.
        var a = WithMeta(MakeRoute("r1", "Alpha", "[[1.0,2],[1,1]]"), """[{"name":"WP1","speed":5.0}]""");
        var b = WithMeta(MakeRoute("r1", "Alpha", "[[1.00,2.0],[1,1]]"), """[{"name":"WP1","speed":5}]""");
        await Assert.That(ResourceContentEquality.RouteEquals(a, b)).IsTrue();
    }

    [Test]
    public async Task RouteEquals_Different_Distance_Returns_False()
    {
        var a = MakeRoute("r1", "Alpha", "[[0,0]]", distance: 100.0);
        var b = MakeRoute("r1", "Alpha", "[[0,0]]", distance: 200.0);
        await Assert.That(ResourceContentEquality.RouteEquals(a, b)).IsFalse();
    }

    // --- Waypoints ---------------------------------------------------

    [Test]
    public async Task WaypointEquals_Same_Content_Returns_True()
    {
        var a = MakeWaypoint("w1", "Anchor", 47.5, 9.5);
        var b = MakeWaypoint("w1", "Anchor", 47.5, 9.5);
        await Assert.That(ResourceContentEquality.WaypointEquals(a, b)).IsTrue();
    }

    [Test]
    public async Task WaypointEquals_Different_Position_Returns_False()
    {
        var a = MakeWaypoint("w1", "Anchor", 47.5, 9.5);
        var b = MakeWaypoint("w1", "Anchor", 47.6, 9.5);
        await Assert.That(ResourceContentEquality.WaypointEquals(a, b)).IsFalse();
    }

    [Test]
    public async Task WaypointEquals_Different_Description_Returns_False()
    {
        var a = MakeWaypoint("w1", "Anchor", 47.5, 9.5);
        a.Description = "5m chain";
        var b = MakeWaypoint("w1", "Anchor", 47.5, 9.5);
        b.Description = "10m chain";
        await Assert.That(ResourceContentEquality.WaypointEquals(a, b)).IsFalse();
    }

    // --- Notes -------------------------------------------------------

    [Test]
    public async Task NoteEquals_Same_Content_Returns_True()
    {
        var a = new SignalkNote
        {
            Id = "n1",
            Title = "Anchorage",
            Description = "Sandy bottom",
            Position = new NotePosition { Latitude = 47.5, Longitude = 9.5 },
        };
        var b = new SignalkNote
        {
            Id = "n1",
            Title = "Anchorage",
            Description = "Sandy bottom",
            Position = new NotePosition { Latitude = 47.5, Longitude = 9.5 },
        };
        await Assert.That(ResourceContentEquality.NoteEquals(a, b)).IsTrue();
    }

    [Test]
    public async Task NoteEquals_Different_Description_Returns_False()
    {
        var a = new SignalkNote
        {
            Id = "n1",
            Title = "Anchorage",
            Description = "Sandy bottom",
            Position = new NotePosition { Latitude = 47.5, Longitude = 9.5 },
        };
        var b = new SignalkNote
        {
            Id = "n1",
            Title = "Anchorage",
            Description = "Rocky bottom",
            Position = new NotePosition { Latitude = 47.5, Longitude = 9.5 },
        };
        await Assert.That(ResourceContentEquality.NoteEquals(a, b)).IsFalse();
    }

    // --- Regions -----------------------------------------------------

    [Test]
    public async Task RegionEquals_Same_Content_Returns_True()
    {
        var a = MakeRegion("rg1", "ZoneA", isHazard: true);
        var b = MakeRegion("rg1", "ZoneA", isHazard: true);
        await Assert.That(ResourceContentEquality.RegionEquals(a, b)).IsTrue();
    }

    [Test]
    public async Task RegionEquals_Different_IsHazard_Returns_False()
    {
        // The HazardousRegionAlarmRule depends on this flag; a change
        // here MUST refire Changed so the alarm rule re-evaluates.
        var a = MakeRegion("rg1", "ZoneA", isHazard: false);
        var b = MakeRegion("rg1", "ZoneA", isHazard: true);
        await Assert.That(ResourceContentEquality.RegionEquals(a, b)).IsFalse();
    }

    [Test]
    public async Task RegionEquals_Different_OuterRings_Returns_False()
    {
        var a = MakeRegion("rg1", "ZoneA", isHazard: false);
        a.OuterRings = new[] { new[] { new[] { 47.0, 9.0 }, new[] { 47.1, 9.1 } } };
        var b = MakeRegion("rg1", "ZoneA", isHazard: false);
        b.OuterRings = new[] { new[] { new[] { 47.0, 9.0 }, new[] { 48.0, 9.0 } } };
        await Assert.That(ResourceContentEquality.RegionEquals(a, b)).IsFalse();
    }

    [Test]
    public async Task RegionEquals_OuterRings_Same_Reference_Returns_True()
    {
        // Defensive: the reference-equal fast-path inside OuterRingsEqual
        // must not regress (covers the common case where ResourceStore
        // forwards the same DTO instance back through Replace - rare in
        // practice but cheap to verify).
        var rings = new[] { new[] { new[] { 47.0, 9.0 }, new[] { 47.1, 9.1 } } };
        var a = MakeRegion("rg1", "ZoneA", isHazard: false);
        a.OuterRings = rings;
        var b = MakeRegion("rg1", "ZoneA", isHazard: false);
        b.OuterRings = rings;
        await Assert.That(ResourceContentEquality.RegionEquals(a, b)).IsTrue();
    }

    // --- The stored JSON ---------------------------------------------
    //
    // An edit writes the cached copy's stored JSON back to the server, so
    // a cache that missed another client's change to any field (one the
    // models do not map included) would undo it.

    private static T Parse<T>(string json) where T : class, IStoredResource =>
        OnaPlotter.Tests.ResourceBodyMergeTests.Read<T>(json);

    [Test]
    public async Task WaypointEquals_UnknownFieldChange_AtEveryLevel_Returns_False()
    {
        const string Base = """
            { "name": "A", "type": "PoI", "feature": { "type": "Feature", "id": "f",
              "geometry": { "type": "Point", "coordinates": [8, 47], "bbox": [8, 47, 8, 47] },
              "properties": { "skIcon": "anchor", "createdAt": "2025-01-01T12:00:00Z" } } }
            """;
        var a = Parse<SignalkWaypoint>(Base);
        await Assert.That(ResourceContentEquality.WaypointEquals(a, Parse<SignalkWaypoint>(Base))).IsTrue();
        foreach (var (from, to) in new[]
        {
            ("\"PoI\"", "\"Race Mark\""),
            ("\"id\": \"f\"", "\"id\": \"g\""),
            ("[8, 47, 8, 47]", "[8, 47, 9, 48]"),
            ("\"anchor\"", "\"buoy\""),
            ("2025-01-01T12:00:00Z", "2025-01-02T12:00:00Z"),
        })
        {
            var b = Parse<SignalkWaypoint>(Base.Replace(from, to));
            await Assert.That(ResourceContentEquality.WaypointEquals(a, b)).IsFalse();
        }
    }

    [Test]
    public async Task WaypointEquals_PropertiesDescriptionChange_Returns_False()
    {
        // The top-level copy wins the lift, so the projection alone would
        // not see the properties copy change.
        var a = Parse<SignalkWaypoint>("""{ "description": "x", "feature": { "properties": { "description": "ona" } } }""");
        var b = Parse<SignalkWaypoint>("""{ "description": "x", "feature": { "properties": { "description": "other" } } }""");
        await Assert.That(ResourceContentEquality.WaypointEquals(a, b)).IsFalse();
    }

    [Test]
    public async Task ServerStampsOnly_AreNoChange()
    {
        // The REST read carries timestamp / $source, a delta may not: a
        // reconcile of a delta-fed copy must not redraw every resource.
        var rest = Parse<SignalkRoute>("""{ "name": "R", "timestamp": "2025-06-02T10:00:00.000Z", "$source": "resources-provider" }""");
        var delta = Parse<SignalkRoute>("""{ "name": "R" }""");
        await Assert.That(ResourceContentEquality.RouteEquals(rest, delta)).IsTrue();
        await Assert.That(ResourceContentEquality.RouteEquals(delta, rest)).IsTrue();
    }

    [Test]
    public async Task StoredJson_PresentOnOneSideOnly_Returns_False()
    {
        // The pin the app applied locally vs the server's echo: the cache
        // takes the echo, which carries the stored JSON an edit needs.
        var local = new SignalkRoute { Name = "R" };
        var echo = Parse<SignalkRoute>("""{ "name": "R" }""");
        await Assert.That(ResourceContentEquality.RouteEquals(local, echo)).IsFalse();
    }

    [Test]
    public async Task UnknownFieldAddedOrRemoved_Returns_False()
    {
        var plain = Parse<SignalkRoute>("""{ "name": "R" }""");
        var extra = Parse<SignalkRoute>("""{ "name": "R", "start": "/resources/waypoints/a" }""");
        await Assert.That(ResourceContentEquality.RouteEquals(plain, extra)).IsFalse();
        await Assert.That(ResourceContentEquality.RouteEquals(extra, plain)).IsFalse();
    }

    [Test]
    public async Task NoteAndRegion_UnknownFieldChange_Returns_False()
    {
        var n1 = Parse<SignalkNote>("""{ "title": "T", "position": { "latitude": 1, "longitude": 2, "altitude": 3 }, "properties": { "r": 1 } }""");
        var n2 = Parse<SignalkNote>("""{ "title": "T", "position": { "latitude": 1, "longitude": 2, "altitude": 4 }, "properties": { "r": 1 } }""");
        var n3 = Parse<SignalkNote>("""{ "title": "T", "position": { "latitude": 1, "longitude": 2, "altitude": 3 }, "properties": { "r": 2 } }""");
        await Assert.That(ResourceContentEquality.NoteEquals(n1, n2)).IsFalse();
        await Assert.That(ResourceContentEquality.NoteEquals(n1, n3)).IsFalse();

        var g1 = Parse<SignalkRegion>("""{ "name": "G", "source": "survey" }""");
        var g2 = Parse<SignalkRegion>("""{ "name": "G", "source": "chart" }""");
        await Assert.That(ResourceContentEquality.RegionEquals(g1, g2)).IsFalse();
    }

    [Test]
    [Arguments("LineString", "[[8,47],[9,48]]", "[[8,47],[9,48.5]]")]
    [Arguments("Point", "[8,47]", "[8,47.5]")]
    [Arguments("Polygon", "[[[8,47],[9,47],[9,48],[8,47]]]", "[[[8,47],[9,47],[9,48.5],[8,47]]]")]
    public async Task StoredJson_OnlyTheCoordinatesChanged_Returns_False(string type, string was, string now)
    {
        // The flat fields are lifted later, so only the JSON differs here.
        bool IsSame(string coordinates) => type switch
        {
            "LineString" => ResourceContentEquality.RouteEquals(At<SignalkRoute>(was), At<SignalkRoute>(coordinates)),
            "Point" => ResourceContentEquality.WaypointEquals(At<SignalkWaypoint>(was), At<SignalkWaypoint>(coordinates)),
            _ => ResourceContentEquality.RegionEquals(At<SignalkRegion>(was), At<SignalkRegion>(coordinates)),
        };
        T At<T>(string coordinates) where T : class, IStoredResource => Parse<T>(
            $$"""{ "name": "A", "feature": { "type": "Feature", "geometry": { "type": "{{type}}", "coordinates": {{coordinates}} } } }""");

        await Assert.That(IsSame(was)).IsTrue();
        await Assert.That(IsSame(now)).IsFalse();
    }

    [Test]
    public async Task StoredJson_SameContent_DifferentSpacing_Returns_True()
    {
        // A reconnect replay of an unchanged resource must stay quiet.
        var a = Parse<SignalkRoute>("""{ "name": "R", "start": { "a": [1, 2] } }""");
        var b = Parse<SignalkRoute>("""{"name":"R","start":{"a":[1,2]}}""");
        await Assert.That(ResourceContentEquality.RouteEquals(a, b)).IsTrue();
    }

    [Test]
    [Arguments("1e99999999999", "10e99999999998", false)]  // cannot be compared as numbers
    [Arguments("1e99999999999", "1e99999999999", true)]
    public async Task RouteEquals_NumberWithAHugeExponent_DoesNotThrow(string was, string now, bool isEqual)
    {
        string Stored(string number) => $$"""{ "name": "R", "speed": {{number}} }""";
        string Coordinates(string number) => $"[[0,{number}]]";

        await Assert.That(ResourceContentEquality.RouteEquals(
            Parse<SignalkRoute>(Stored(was)), Parse<SignalkRoute>(Stored(now)))).IsEqualTo(isEqual);
        await Assert.That(ResourceContentEquality.RouteEquals(
            MakeRoute("r1", "R", Coordinates(was)), MakeRoute("r1", "R", Coordinates(now)))).IsEqualTo(isEqual);
    }

    // --- Helpers -----------------------------------------------------

    private static SignalkRoute MakeRoute(
        string id, string name, string coordinatesJson, double? distance = null)
    {
        using var doc = JsonDocument.Parse(coordinatesJson);
        return new SignalkRoute
        {
            Id = id,
            Name = name,
            Distance = distance,
            Feature = new GeoJsonFeature
            {
                Type = "Feature",
                Geometry = new GeoJsonGeometry
                {
                    Type = "LineString",
                    Coordinates = doc.RootElement.Clone(),
                },
            },
        };
    }

    // Gives the route a properties block, with coordinatesMeta when
    // metaJson is non-null.
    private static SignalkRoute WithMeta(SignalkRoute route, string? metaJson)
    {
        JsonElement? meta = null;
        if (metaJson is not null)
        {
            using var doc = JsonDocument.Parse(metaJson);
            meta = doc.RootElement.Clone();
        }
        route.Feature!.Properties = new GeoJsonProperties { Name = route.Name, CoordinatesMeta = meta };
        return route;
    }

    private static SignalkWaypoint MakeWaypoint(
        string id, string name, double lat, double lon)
    {
        return new SignalkWaypoint
        {
            Id = id,
            Name = name,
            Latitude = lat,
            Longitude = lon,
        };
    }

    private static SignalkRegion MakeRegion(string id, string name, bool isHazard)
    {
        return new SignalkRegion
        {
            Id = id,
            Name = name,
            IsHazard = isHazard,
        };
    }
}
