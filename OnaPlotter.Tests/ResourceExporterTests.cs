using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the exact wire shape ResourceExporter emits per resource
/// type / format pair. These are interop contracts: any downstream
/// tool that successfully imports the GPX / GeoJSON output today
/// must keep importing tomorrow. A future tweak that would drop a
/// tag or rename a property breaks the shape and these tests fail
/// loud.
/// </summary>
public class ResourceExporterTests
{
    // ---------------- Route -----------------------------------------

    private static readonly ShareStamp Nobody = new(new(null, null, null), DateTimeOffset.UnixEpoch);

    [Test]
    public async Task RouteGpx_EmitsRteWithRteptsInLatLonOrder()
    {
        var route = MakeRoute("Passage A", "Two-leg test",
            // GeoJSON [lon, lat]
            [[8.5, 47.4], [8.6, 47.5], [8.7, 47.6]]);

        var gpx = ResourceExporter.RouteGpx(route);
        await Assert.That(gpx).IsNotNull();
        await Assert.That(gpx!).Contains("<rte");
        await Assert.That(gpx).Contains("<name>Passage A</name>");
        await Assert.That(gpx).Contains("<desc>Two-leg test</desc>");
        // Lat/lon are GPX attribute names; values must be the
        // [lat, lon] swap of the GeoJSON [lon, lat] order.
        await Assert.That(gpx).Contains("lat=\"47.400000\"");
        await Assert.That(gpx).Contains("lon=\"8.500000\"");
        await Assert.That(gpx).Contains("lat=\"47.600000\"");
    }

    [Test]
    [Arguments(null)]
    [Arguments(" ")]
    public async Task ADescriptionThatStandsOnlyInTheProperties_IsInTheFile(string? own)
    {
        var route = MakeRoute("Passage C", own, [[8.5, 47.4], [8.6, 47.5]]);
        route.Feature!.Properties = new GeoJsonProperties { Description = "Keep the red buoy to port" };

        await Assert.That(ResourceExporter.RouteGpx(route)!).Contains("<desc>Keep the red buoy to port</desc>");
        using var json = JsonDocument.Parse(ResourceExporter.RouteGeoJson(route)!);
        await Assert.That(json.RootElement.GetProperty("properties").GetProperty("description").GetString())
            .IsEqualTo("Keep the red buoy to port");
    }

    [Test]
    public async Task RouteGeoJson_EmitsLineStringInLonLatOrder()
    {
        var route = MakeRoute("Passage B", null, [[8.5, 47.4], [8.6, 47.5]]);
        route.Distance = 12345.6;

        var json = ResourceExporter.RouteGeoJson(route);
        await Assert.That(json).IsNotNull();

        using var doc = JsonDocument.Parse(json!);
        var root = doc.RootElement;
        await Assert.That(root.GetProperty("type").GetString()).IsEqualTo("Feature");
        await Assert.That(root.GetProperty("geometry").GetProperty("type").GetString())
            .IsEqualTo("LineString");

        var coords = root.GetProperty("geometry").GetProperty("coordinates");
        await Assert.That(coords.GetArrayLength()).IsEqualTo(2);
        await Assert.That(coords[0][0].GetDouble()).IsEqualTo(8.5);   // lon first
        await Assert.That(coords[0][1].GetDouble()).IsEqualTo(47.4);  // lat second

        // Distance survives so a re-import doesn't recompute.
        await Assert.That(root.GetProperty("properties").GetProperty("distance").GetDouble())
            .IsEqualTo(12345.6);
    }

    [Test]
    public async Task RouteGpx_NullWhenGeometryMissing()
    {
        var route = new SignalkRoute { Name = "Empty" };
        await Assert.That(ResourceExporter.RouteGpx(route)).IsNull();
        await Assert.That(ResourceExporter.RouteGeoJson(route)).IsNull();
    }

    [Test]
    public async Task RouteGpx_NumberedNamesLeftOut()
    {
        // WP1..WPn say nothing a reader's own numbering doesn't: bare
        // positions, as before point meta was exported.
        var route = MakeRoute("Plain", null, [[8.5, 47.4], [8.6, 47.5]],
            """[{"name":"WP1"},{"name":"WP2"}]""");

        var gpx = ResourceExporter.RouteGpx(route)!;

        await Assert.That(gpx).Contains("<rtept lat=\"47.400000\" lon=\"8.500000\" />");
        await Assert.That(gpx).DoesNotContain("WP1");
        await Assert.That(gpx).DoesNotContain("<desc>");
    }

    [Test]
    public async Task RouteGpx_PointMeta_NameThenDesc()
    {
        // The numbered name WP3 is left out.
        var route = MakeRoute("Meta", null, [[8.5, 47.4], [8.6, 47.5], [8.7, 47.6]],
            """[{"name":"Buoy A","description":"red can"},null,{"name":"WP3","description":"Reef & <rocks>"}]""");

        var gpx = ResourceExporter.RouteGpx(route)!;

        await Assert.That(gpx).Contains("<name>Buoy A</name>\n      <desc>red can</desc>");
        await Assert.That(gpx).Contains("<rtept lat=\"47.600000\" lon=\"8.700000\">\n      <desc>Reef &amp; &lt;rocks&gt;</desc>");
        await Assert.That(gpx).DoesNotContain("WP3");
    }

    [Test]
    public async Task RouteGpx_UnsafeStoredName_ExportedAsOnaPlotterWritesIt()
    {
        // A peer client stored a name with an NMEA-reserved comma and a
        // repeat; the export shows the names RouteFeatureBody would write
        // (the repeat falls back to WP2, which is left out).
        var route = MakeRoute("Peer", null, [[8.5, 47.4], [8.6, 47.5]],
            """[{"name":"Buoy, A"},{"name":"buoy a"}]""");

        var gpx = ResourceExporter.RouteGpx(route)!;

        await Assert.That(gpx).Contains("<name>Buoy A</name>");
        await Assert.That(gpx).DoesNotContain("buoy a");
        await Assert.That(gpx).DoesNotContain("WP2");
    }

    [Test]
    [Arguments("[8.6,null]")]
    [Arguments("[\"x\",47.5]")]
    [Arguments("[8.6]")]
    [Arguments("[8.6,95]")]
    [Arguments("null")]
    public async Task ARouteWithAPointThatCannotBeRead_IsNotExported(string bad)
    {
        // Without the point, the file would hold a leg nobody planned.
        var route = MakeRoute("Gap", null, []);
        route.Feature!.Geometry!.Coordinates = JsonDocument.Parse($"[[8.5,47.4],{bad},[8.7,47.6]]").RootElement.Clone();

        await Assert.That(ResourceExporter.RouteGpx(route)).IsNull();
        await Assert.That(ResourceExporter.RouteGeoJson(route)).IsNull();
    }

    [Test]
    public async Task ARouteAcrossTheDateLine_IsWrittenWithLongitudesGpxHas()
    {
        var route = MakeRoute("Fiji", null, [[179.5, -17.5], [180.5, -17.6]]);

        await Assert.That(ResourceExporter.RouteGpx(route)!).Contains("<rtept lat=\"-17.600000\" lon=\"-179.500000\" />");
    }

    [Test]
    [Arguments(95.0, 8.0)]
    [Arguments(double.NaN, 8.0)]
    [Arguments(47.0, double.PositiveInfinity)]
    public async Task APinThatIsNotOnTheChart_IsNotExported(double lat, double lon)
    {
        var waypoint = new SignalkWaypoint { Name = "A", Latitude = lat, Longitude = lon };
        var note = new SignalkNote { Title = "A", Position = new() { Latitude = lat, Longitude = lon } };

        await Assert.That(ResourceExporter.WaypointGpx(waypoint)).IsNull();
        await Assert.That(ResourceExporter.WaypointGeoJson(waypoint, Nobody)).IsNull();
        await Assert.That(ResourceExporter.NoteGeoJson(note)).IsNull();
    }

    [Test]
    public async Task RouteGpx_XmlInvalidCharacters_DroppedNotThrown()
    {
        // A peer client or a GeoJSON import stored a control character;
        // the XML writer would throw on it.
        var route = MakeRoute("Bad\u0001name", "d\u0008esc", [[8.5, 47.4], [8.6, 47.5]],
            """[{"name":"Buoy A","description":"bad \u0001 char"},{"description":"\u0002"}]""");

        var gpx = ResourceExporter.RouteGpx(route)!;

        await Assert.That(gpx).Contains("<name>Badname</name>");
        await Assert.That(gpx).Contains("<desc>desc</desc>");
        await Assert.That(gpx).Contains("<desc>bad  char</desc>");
        // A description of nothing but invalid characters writes no desc.
        await Assert.That(gpx).Contains("<rtept lat=\"47.500000\" lon=\"8.600000\" />");
    }

    [Test]
    [Arguments(null)]
    // Numbered names and another client's keys say nothing about a point.
    [Arguments("""[{"name":"WP1"},{"href":"/resources/waypoints/x"}]""")]
    public async Task RouteGeoJson_WithoutPointMeta_HasNoCoordinatesMeta(string? meta)
    {
        var route = MakeRoute("Plain", "d", [[8.5, 47.4], [8.6, 47.5]], meta);

        var json = ResourceExporter.RouteGeoJson(route)!;

        await Assert.That(json).DoesNotContain("coordinatesMeta");
        using var doc = JsonDocument.Parse(json);
        var props = doc.RootElement.GetProperty("properties");
        await Assert.That(props.EnumerateObject().Select(p => p.Name).ToArray())
            .IsEquivalentTo(new[] { "name", "description", "distance" });
    }

    [Test]
    public async Task RouteGeoJson_PointMeta_OneEntryPerExportedPoint()
    {
        var route = MakeRoute("Meta", null, [[8.5, 47.4], [8.7, 47.6]],
            """[{"name":"Buoy A","description":"red can"},{"name":"WP2"}]""");

        using var doc = JsonDocument.Parse(ResourceExporter.RouteGeoJson(route)!);
        var meta = doc.RootElement.GetProperty("properties").GetProperty("coordinatesMeta");

        await Assert.That(meta.GetArrayLength()).IsEqualTo(2);
        await Assert.That(meta[0].GetRawText().Replace(" ", "").Replace("\n", "").Replace("\r", ""))
            .IsEqualTo("""{"name":"BuoyA","description":"redcan"}""");
        await Assert.That(meta[1].GetProperty("name").GetString()).IsEqualTo("WP2");
        await Assert.That(meta[1].TryGetProperty("description", out _)).IsFalse();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task WaypointGeoJson_DescriptionOnlyWhenPresent(string? none)
    {
        var w = new SignalkWaypoint { Name = "A", Description = "Sand", Latitude = 47.2, Longitude = 8.7 };
        var bare = new SignalkWaypoint { Name = "B", Description = none, Latitude = 47.2, Longitude = 8.7 };

        using var doc = JsonDocument.Parse(ResourceExporter.WaypointGeoJson(w, Nobody)!);
        await Assert.That(doc.RootElement.GetProperty("properties").GetProperty("description").GetString())
            .IsEqualTo("Sand");
        using var bareDoc = JsonDocument.Parse(ResourceExporter.WaypointGeoJson(bare, Nobody)!);
        await Assert.That(bareDoc.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray())
            .IsEquivalentTo(new[] { "name", "sharedAt" });
    }

    [Test]
    public async Task WaypointGeoJson_SaysWhoExportedItAndWhen()
    {
        var w = new SignalkWaypoint { Name = "A", Latitude = 47.2, Longitude = 8.7 };
        var stamp = new ShareStamp(new("Ona", null, "HE1234"), new DateTimeOffset(2026, 12, 26, 14, 5, 0, TimeSpan.Zero));

        using var doc = JsonDocument.Parse(ResourceExporter.WaypointGeoJson(w, stamp)!);
        var properties = doc.RootElement.GetProperty("properties");

        await Assert.That(properties.GetProperty("sharedBy").GetRawText().ReplaceLineEndings("").Replace(" ", ""))
            .IsEqualTo("""{"name":"Ona","callSign":"HE1234"}""");
        await Assert.That(properties.GetProperty("sharedAt").GetString()).IsEqualTo("2026-12-26T14:05:00.0000000Z");
    }

    [Test]
    public async Task WaypointGpx_EmitsDescWhenPresent()
    {
        var w = new SignalkWaypoint { Name = "A", Description = "Sand & mud", Latitude = 47.2, Longitude = 8.7 };
        var bare = new SignalkWaypoint { Name = "B", Latitude = 47.2, Longitude = 8.7 };

        await Assert.That(ResourceExporter.WaypointGpx(w)!).Contains("<name>A</name>\n    <desc>Sand &amp; mud</desc>");
        await Assert.That(ResourceExporter.WaypointGpx(bare)!).DoesNotContain("<desc>");
    }

    // ---------------- Waypoint --------------------------------------

    [Test]
    public async Task WaypointGpx_EmitsWptWithName()
    {
        var w = new SignalkWaypoint
        {
            Name = "Marker Buoy",
            Latitude = 47.4,
            Longitude = 8.5,
        };
        var gpx = ResourceExporter.WaypointGpx(w);
        await Assert.That(gpx).IsNotNull();
        await Assert.That(gpx!).Contains("<wpt");
        await Assert.That(gpx).Contains("lat=\"47.400000\"");
        await Assert.That(gpx).Contains("lon=\"8.500000\"");
        await Assert.That(gpx).Contains("<name>Marker Buoy</name>");
    }

    [Test]
    public async Task WaypointGeoJson_EmitsPointInLonLatOrder()
    {
        var w = new SignalkWaypoint
        {
            Name = "Marker",
            Latitude = 47.4,
            Longitude = 8.5,
        };
        var json = ResourceExporter.WaypointGeoJson(w, Nobody);
        using var doc = JsonDocument.Parse(json!);
        var coords = doc.RootElement.GetProperty("geometry").GetProperty("coordinates");
        await Assert.That(coords[0].GetDouble()).IsEqualTo(8.5);   // lon
        await Assert.That(coords[1].GetDouble()).IsEqualTo(47.4);  // lat
    }

    [Test]
    public async Task GeoJson_OfWhatHasNoName_HasAnEmptyOne()
    {
        var route = MakeRoute("", null, [[8.5, 47.4], [8.6, 47.5]]);
        route.Name = null;
        var note = new SignalkNote { Position = new NotePosition { Latitude = 47.3, Longitude = 8.6 } };
        var waypoint = new SignalkWaypoint { Latitude = 47.2, Longitude = 8.7 };
        var region = new SignalkRegion { OuterRings = [[[47.0, 8.0], [47.1, 8.0], [47.1, 8.1]]] };

        foreach (var json in new[]
        {
            ResourceExporter.RouteGeoJson(route)!,
            ResourceExporter.WaypointGeoJson(waypoint, Nobody)!,
            ResourceExporter.RegionGeoJson(region)!,
        })
        {
            using var doc = JsonDocument.Parse(json);
            var properties = doc.RootElement.GetProperty("properties");
            await Assert.That(doc.RootElement.GetProperty("type").GetString()).IsEqualTo("Feature");
            await Assert.That(properties.GetProperty("name").GetString()).IsEqualTo("");
        }

        using var noted = JsonDocument.Parse(ResourceExporter.NoteGeoJson(note)!);
        var texts = noted.RootElement.GetProperty("properties");
        await Assert.That(noted.RootElement.GetProperty("type").GetString()).IsEqualTo("Feature");
        await Assert.That((texts.GetProperty("title").GetString(), texts.GetProperty("description").GetString()))
            .IsEqualTo(("", ""));
        foreach (var json in new[] { ResourceExporter.RouteGeoJson(route)!, ResourceExporter.RegionGeoJson(region)! })
        {
            using var doc = JsonDocument.Parse(json);
            await Assert.That(doc.RootElement.GetProperty("properties").GetProperty("description").GetString()).IsEqualTo("");
        }
    }

    // Coordinate metadata of another client may stop before the line does, and
    // its blank descriptions say nothing.
    [Test]
    public async Task RouteGeoJson_PointDataThatStopsShortOrIsBlank_AddsNoDescription()
    {
        var route = MakeRoute("Short", null, [[8.5, 47.4], [8.6, 47.5], [8.7, 47.6]],
            """[{"name":"Buoy A","description":"  "}]""");

        using var doc = JsonDocument.Parse(ResourceExporter.RouteGeoJson(route)!);
        var meta = doc.RootElement.GetProperty("properties").GetProperty("coordinatesMeta");

        await Assert.That(meta.GetArrayLength()).IsEqualTo(3);
        await Assert.That(meta.EnumerateArray().Any(entry => entry.TryGetProperty("description", out _))).IsFalse();
    }

    [Test]
    [Arguments(null, null)]
    [Arguments(91.0, 8.0)]
    public async Task ANoteThatIsNotOnTheChart_IsNotExported(double? lat, double? lon)
    {
        var note = new SignalkNote
        {
            Title = "Fuel",
            Position = lat is { } a && lon is { } b ? new NotePosition { Latitude = a, Longitude = b } : null,
        };

        await Assert.That(ResourceExporter.NoteGpx(note)).IsNull();
        await Assert.That(ResourceExporter.NoteGeoJson(note)).IsNull();
    }

    [Test]
    public async Task RegionGeoJson_ClosesARingThatEndsOnTheSameLatitudeAsItStarts()
    {
        var region = new SignalkRegion { OuterRings = [[[47.0, 8.0], [47.1, 8.0], [47.0, 8.1]]] };

        using var doc = JsonDocument.Parse(ResourceExporter.RegionGeoJson(region)!);
        var ring = doc.RootElement.GetProperty("geometry").GetProperty("coordinates")[0];

        await Assert.That((ring.GetArrayLength(), ring[3][0].GetDouble(), ring[3][1].GetDouble())).IsEqualTo((4, 8.0, 47.0));
    }

    [Test]
    public async Task WaypointGpx_NullWhenLatLonMissing()
    {
        var w = new SignalkWaypoint { Name = "No-pos" };
        await Assert.That(ResourceExporter.WaypointGpx(w)).IsNull();
        await Assert.That(ResourceExporter.WaypointGeoJson(w, Nobody)).IsNull();
    }

    // ---------------- Note ------------------------------------------

    [Test]
    public async Task NoteGpx_RoundTripsTitleAndDescription()
    {
        // Notes have no native GPX shape so they degrade to <wpt>
        // with title in <name> and description in <desc>. Common
        // GPX-aware tools preserve both fields on round-trip;
        // pinning the tag mapping here so a future "use <cmt>
        // instead of <desc>" change doesn't break that quietly.
        var n = new SignalkNote
        {
            Title = "Anchorage Notes",
            Description = "Good holding in 5m mud, watch the rocks N",
            Position = new NotePosition { Latitude = 47.4, Longitude = 8.5 },
        };
        var gpx = ResourceExporter.NoteGpx(n);
        await Assert.That(gpx!).Contains("<name>Anchorage Notes</name>");
        await Assert.That(gpx).Contains("<desc>Good holding in 5m mud, watch the rocks N</desc>");
    }

    [Test]
    public async Task NoteGeoJson_EmitsTitleNotName()
    {
        // SignalK Note uses "title" not "name". Keep the field name
        // on export so a Note re-imported via a SignalK-aware tool
        // lands as a Note, not a Waypoint.
        var n = new SignalkNote
        {
            Title = "Anchorage",
            Description = "Notes here",
            Position = new NotePosition { Latitude = 47.4, Longitude = 8.5 },
        };
        var json = ResourceExporter.NoteGeoJson(n)!;
        using var doc = JsonDocument.Parse(json);
        var props = doc.RootElement.GetProperty("properties");
        await Assert.That(props.GetProperty("title").GetString()).IsEqualTo("Anchorage");
        await Assert.That(props.GetProperty("description").GetString()).IsEqualTo("Notes here");
    }

    // ---------------- Region ----------------------------------------

    [Test]
    public async Task RegionGeoJson_SinglePolygon_ClosesRing()
    {
        // OuterRings are stored as [lat, lon]. The export
        // must swap to [lon, lat] AND close the ring (first = last)
        // per RFC 7946 - some downstream tools (mapbox-gl, QGIS)
        // refuse the polygon if the ring isn't closed.
        var region = new SignalkRegion
        {
            Name = "Restricted Anchorage",
            Description = "No anchoring",
            OuterRings =
            [
                [
                    [47.4, 8.5],
                    [47.4, 8.6],
                    [47.5, 8.6],
                    [47.5, 8.5],
                    // Intentionally NOT closed; exporter must close.
                ],
            ],
        };

        var json = ResourceExporter.RegionGeoJson(region)!;
        using var doc = JsonDocument.Parse(json);
        var geom = doc.RootElement.GetProperty("geometry");
        await Assert.That(geom.GetProperty("type").GetString()).IsEqualTo("Polygon");
        var ring = geom.GetProperty("coordinates")[0];
        await Assert.That(ring.GetArrayLength()).IsEqualTo(5);  // 4 + closure
        // First vs last: same point.
        await Assert.That(ring[0][0].GetDouble()).IsEqualTo(ring[4][0].GetDouble());
        await Assert.That(ring[0][1].GetDouble()).IsEqualTo(ring[4][1].GetDouble());
        // [lon, lat] order in the swap.
        await Assert.That(ring[0][0].GetDouble()).IsEqualTo(8.5);
        await Assert.That(ring[0][1].GetDouble()).IsEqualTo(47.4);
    }

    [Test]
    public async Task RegionGeoJson_MultipleRings_BecomesMultiPolygon()
    {
        var region = new SignalkRegion
        {
            Name = "Two-island restricted area",
            OuterRings =
            [
                [[47.4, 8.5], [47.4, 8.6], [47.5, 8.5], [47.4, 8.5]],
                [[48.0, 9.0], [48.0, 9.1], [48.1, 9.0], [48.0, 9.0]],
            ],
        };
        var json = ResourceExporter.RegionGeoJson(region)!;
        using var doc = JsonDocument.Parse(json);
        await Assert.That(doc.RootElement.GetProperty("type").GetString()).IsEqualTo("Feature");
        await Assert.That(doc.RootElement.GetProperty("geometry").GetProperty("type").GetString())
            .IsEqualTo("MultiPolygon");
    }

    [Test]
    [Arguments(1, true)]
    [Arguments(2, true)]
    [Arguments(1, false)]
    public async Task RegionGeoJson_HazardMark_SurvivesExportAndImport(int rings, bool isHazard)
    {
        var region = new SignalkRegion
        {
            Name = "Reef",
            IsHazard = isHazard,
            OuterRings = [.. Enumerable.Range(0, rings).Select(i => new double[][] { [47 + i, 8], [47 + i, 8.1], [47.1 + i, 8] })],
        };

        var json = ResourceExporter.RegionGeoJson(region)!;
        var imported = ResourceImporter.ParseGeoJson(json).Regions;

        await Assert.That(imported.Count).IsEqualTo(rings);
        await Assert.That(imported.All(r => r.IsHazard == isHazard)).IsTrue();
        await Assert.That(json.Contains("isHazard")).IsEqualTo(isHazard);
    }

    [Test]
    public async Task RegionGeoJson_NullWhenNoRings()
    {
        var region = new SignalkRegion { Name = "Empty" };
        await Assert.That(ResourceExporter.RegionGeoJson(region)).IsNull();
    }

    // ---------------- TRIP (history segment) -------------------------

    [Test]
    public async Task TripGpx_EmitsTrkSegmentWithTimestampedPoints()
    {
        // Two-point synthetic trip. GPX must wrap as <trk><trkseg>
        // with <trkpt><time> per fix; standard GPX-aware tools treat
        // it as a track, not a route.
        var t0 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        var pts = new[]
        {
            new TrackPoint(t0,                47.4, 8.5,  null, null, null, null, null, null),
            new TrackPoint(t0.AddMinutes(1),  47.5, 8.6,  null, null, null, null, null, null),
        };

        var gpx = ResourceExporter.TripGpx("Test trip", pts);

        await Assert.That(gpx).IsNotNull();
        await Assert.That(gpx).Contains("<trk");
        await Assert.That(gpx).Contains("<trkseg");
        await Assert.That(gpx).Contains("<trkpt lat=\"47.400000\" lon=\"8.500000\"");
        await Assert.That(gpx).Contains("<trkpt lat=\"47.500000\" lon=\"8.600000\"");
        await Assert.That(gpx).Contains("<name>Test trip</name>");
        // 'o' format suffix for UTC kind ends with Z.
        await Assert.That(gpx).Contains("Z</time>");
    }

    [Test]
    public async Task TripGpx_DefaultOptions_DoesNotDeclareTrackPointExtensionNs()
    {
        // Bare export (no caller-supplied options) keeps the plain
        // backward-compatible shape: no gpxtpx namespace declaration,
        // no per-trkpt <extensions> wrapper, so consumers that expect
        // plain GPX get byte-identical output for the same
        // TrackPoint stream.
        var t0 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        var pts = new[]
        {
            new TrackPoint(t0,                47.4, 8.5, 5.0, 1.5708, null, null, null, null, 12.4),
            new TrackPoint(t0.AddMinutes(1),  47.5, 8.6, 5.1, 1.5710, null, null, null, null, 12.0),
        };

        var gpx = ResourceExporter.TripGpx("T", pts);

        await Assert.That(gpx).IsNotNull();
        await Assert.That(gpx).DoesNotContain("xmlns:gpxtpx");
        await Assert.That(gpx).DoesNotContain("<extensions>");
        await Assert.That(gpx).DoesNotContain("TrackPointExtension");
    }

    [Test]
    public async Task TripGpx_CourseOption_ConvertsRadiansToDegreesAndWraps()
    {
        // CourseOverGround on TrackPoint is radians (SignalK convention).
        // <gpxtpx:course> is degrees-true [0..360). 0 rad -> 0.0 deg;
        // pi -> 180.0; -pi/2 -> wraps to 270.0; 2pi -> wraps to 0.
        var t0 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        var pts = new[]
        {
            new TrackPoint(t0,                47.4, 8.5, null, 0.0, null, null, null, null, null),
            new TrackPoint(t0.AddMinutes(1),  47.5, 8.6, null, Math.PI, null, null, null, null, null),
            new TrackPoint(t0.AddMinutes(2),  47.6, 8.7, null, -Math.PI / 2, null, null, null, null, null),
        };

        var gpx = ResourceExporter.TripGpx("T", pts, new GpxTrackPointOptions(Course: true));

        await Assert.That(gpx).IsNotNull();
        await Assert.That(gpx).Contains(">0.0</");
        await Assert.That(gpx).Contains(">180.0</");
        await Assert.That(gpx).Contains(">270.0</");
        await Assert.That(gpx).Contains(":course>");
    }

    [Test]
    public async Task TripGpx_AllOptions_SkipsFieldsPerPointWhenSourceIsNull()
    {
        // First point has SOG only; second has depth only. The per-
        // point extension should carry just the present field; the
        // other elements must NOT be emitted with placeholder /
        // sentinel values - downstream consumers would treat 0 as
        // a real reading.
        var t0 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        var pts = new[]
        {
            new TrackPoint(t0,                47.4, 8.5, 5.0,  null, null, null, null, null, null),
            new TrackPoint(t0.AddMinutes(1),  47.5, 8.6, null, null, null, null, null, null, 8.0),
        };

        var gpx = ResourceExporter.TripGpx("T", pts, new GpxTrackPointOptions(Speed: true, Course: true, Depth: true));

        await Assert.That(gpx).IsNotNull();
        await Assert.That(gpx).Contains(":speed>5.00</");
        await Assert.That(gpx).Contains(":depth>8.00</");
        // Neither point has COG; the element must be absent entirely.
        await Assert.That(gpx).DoesNotContain(":course>");
    }

    [Test]
    public async Task TripGpx_AllOptions_OmitsExtensionsWrapperWhenPointHasNoFields()
    {
        // Point with every option field null shouldn't produce an
        // empty <extensions><TrackPointExtension/></extensions> tree -
        // the wrapper is skipped at source so the file stays as
        // small as the data warrants.
        var t0 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        var pts = new[]
        {
            new TrackPoint(t0,                47.4, 8.5, null, null, null, null, null, null, null),
            new TrackPoint(t0.AddMinutes(1),  47.5, 8.6, null, null, null, null, null, null, null),
        };

        var gpx = ResourceExporter.TripGpx("T", pts, new GpxTrackPointOptions(Speed: true, Course: true, Depth: true));

        await Assert.That(gpx).IsNotNull();
        // The gpxtpx namespace IS declared (caller asked for it) but
        // no per-trkpt extension content is present.
        await Assert.That(gpx).Contains("xmlns:gpxtpx");
        await Assert.That(gpx).DoesNotContain("<extensions>");
        await Assert.That(gpx).DoesNotContain(":TrackPointExtension");
    }

    [Test]
    public async Task ATripOfFewerThanTwoPoints_IsNotExported()
    {
        // Single fix isn't a track. Pin: caller-side UI shouldn't
        // offer Export on these, but the helper guards defensively
        // so a stale list-cache state can't ship a one-point GPX.
        var t0 = TestClock.FixedUtcNow;
        var single = new[] {
            new TrackPoint(t0, 47.0, 8.0, null, null, null, null, null, null)
        };
        await Assert.That(ResourceExporter.TripGpx("Solo", single)).IsNull();
        await Assert.That(ResourceExporter.TripGpx("Solo", [])).IsNull();
        var segment = new TrackSegment(
            StartUtc: t0, EndUtc: t0,
            StartLat: 0, StartLon: 0, EndLat: 0, EndLon: 0,
            DistanceMetres: 0,
            SogAvgMs: null, SogMaxMs: null, SogMinMs: null,
            WindSpeedAvgMs: null, FirstPoint: 0, PointCount: 1, IsStationary: true);
        await Assert.That(ResourceExporter.TripGeoJson("Solo", segment, single)).IsNull();
    }

    [Test]
    public async Task TripGeoJson_BuildsLineStringWithStatsProperties()
    {
        var t0 = new DateTime(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);
        var pts = new[]
        {
            new TrackPoint(t0,                47.4, 8.5,  3.0, null, null, null, null, null),
            new TrackPoint(t0.AddMinutes(10), 47.5, 8.6,  3.5, null, null, null, null, null),
        };
        var seg = new TrackSegment(
            StartUtc: t0,
            EndUtc: t0.AddMinutes(10),
            StartLat: 47.4, StartLon: 8.5,
            EndLat: 47.5, EndLon: 8.6,
            DistanceMetres: 1234.0,
            SogAvgMs: 3.25, SogMaxMs: 3.5, SogMinMs: 3.0,
            WindSpeedAvgMs: 5.5,
            FirstPoint: 0, PointCount: 2,
            IsStationary: false);

        var json = ResourceExporter.TripGeoJson("Trip A", seg, pts);

        await Assert.That(json).IsNotNull();
        await Assert.That(json).Contains("\"type\": \"Feature\"");
        await Assert.That(json).Contains("\"type\": \"LineString\"");
        // Coordinates are [lon, lat] per RFC 7946.
        await Assert.That(json).Contains("8.5");
        await Assert.That(json).Contains("47.4");
        await Assert.That(json).Contains("\"name\": \"Trip A\"");
        await Assert.That(json).Contains("\"distanceMeters\": 1234");
        await Assert.That(json).Contains("\"sogAvgMs\": 3.25");
        await Assert.That(json).Contains("\"sogMaxMs\": 3.5");
        await Assert.That(json).Contains("\"twsAvgMs\": 5.5");
        await Assert.That(json).Contains("\"isStationary\": false");
        await Assert.That(json).Contains("\"pointCount\": 2");
        await Assert.That(json).Contains("\"startUtc\": \"2026-04-30T12:00:00.0000000Z\"");
        await Assert.That(json).Contains("\"endUtc\": \"2026-04-30T12:10:00.0000000Z\"");
    }

    // ---------------- helpers ---------------------------------------

    private static SignalkRoute MakeRoute(string name, string? description, double[][] coordsLonLat,
        string? coordinatesMetaJson = null)
    {
        // Build a JsonElement that looks like the SignalK route
        // payload: feature.geometry.coordinates is the lon/lat array.
        var json = JsonSerializer.Serialize(coordsLonLat);
        using var doc = JsonDocument.Parse(json);
        return new SignalkRoute
        {
            Name = name,
            Description = description,
            Feature = new GeoJsonFeature
            {
                Type = "Feature",
                Geometry = new GeoJsonGeometry
                {
                    Type = "LineString",
                    Coordinates = doc.RootElement.Clone(),
                },
                Properties = coordinatesMetaJson is null ? null : new GeoJsonProperties
                {
                    CoordinatesMeta = JsonDocument.Parse(coordinatesMetaJson).RootElement.Clone(),
                },
            },
        };
    }
}
