using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the import side of the GPX / GeoJSON contract pair. Each
/// shape ResourceExporter emits must round-trip through
/// ResourceImporter back into a recognisable typed record. Format
/// detection is content-sniffing, not extension-based, so the same
/// payload imports regardless of whether the helm renamed it.
/// </summary>
public class ResourceImporterTests
{
    // ---------------- Format detection -----------------------------

    [Test]
    public async Task DetectFormat_LeadingAngleBracket_IsGpx()
    {
        await Assert.That(ResourceImporter.DetectFormat("<?xml version=\"1.0\"?><gpx />"))
            .IsEqualTo(ImportFormat.Gpx);
    }

    [Test]
    public async Task DetectFormat_LeadingBrace_IsGeoJson()
    {
        await Assert.That(ResourceImporter.DetectFormat("  {\"type\":\"Feature\"}"))
            .IsEqualTo(ImportFormat.GeoJson);
    }

    [Test]
    public async Task DetectFormat_LeadingBracket_IsGeoJson()
    {
        await Assert.That(ResourceImporter.DetectFormat("[{\"type\":\"Feature\"}]"))
            .IsEqualTo(ImportFormat.GeoJson);
    }

    [Test]
    public async Task DetectFormat_EmptyOrUnknown_IsNull()
    {
        await Assert.That(ResourceImporter.DetectFormat("")).IsNull();
        await Assert.That(ResourceImporter.DetectFormat("   ")).IsNull();
        await Assert.That(ResourceImporter.DetectFormat("hello")).IsNull();
    }

    // ---------------- GPX parsing ----------------------------------

    [Test]
    public async Task ParseGpx_RouteAndWaypoint()
    {
        var gpx = """
        <?xml version="1.0" encoding="utf-8"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <wpt lat="47.4" lon="8.5"><name>Buoy A</name><desc>Notes here</desc></wpt>
            <rte>
                <name>Passage</name>
                <desc>Two-leg test</desc>
                <rtept lat="47.4" lon="8.5"/>
                <rtept lat="47.5" lon="8.6"/>
                <rtept lat="47.6" lon="8.7"/>
            </rte>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);

        await Assert.That(result.Routes.Count).IsEqualTo(1);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Passage");
        await Assert.That(result.Routes[0].Description).IsEqualTo("Two-leg test");
        await Assert.That(result.Routes[0].CoordsLatLon.Length).IsEqualTo(3);
        await Assert.That(result.Routes[0].CoordsLatLon[0][0]).IsEqualTo(47.4);
        await Assert.That(result.Routes[0].CoordsLatLon[0][1]).IsEqualTo(8.5);

        await Assert.That(result.Waypoints.Count).IsEqualTo(1);
        await Assert.That(result.Waypoints[0].Name).IsEqualTo("Buoy A");
        await Assert.That(result.Waypoints[0].Description).IsEqualTo("Notes here");
        await Assert.That(result.Waypoints[0].Lat).IsEqualTo(47.4);

        // GPX has no native note / region shape -> empty.
        await Assert.That(result.Notes.Count).IsEqualTo(0);
        await Assert.That(result.Regions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ParseGpx_RouteWithLessThanTwoPoints_IsSkipped()
    {
        // GPX writers occasionally emit empty <rte> stubs. Drop
        // them silently rather than fail the import for the
        // legitimate routes alongside.
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <rte><name>Empty</name></rte>
            <rte><name>SinglePoint</name><rtept lat="47" lon="8"/></rte>
            <rte><name>Valid</name>
                <rtept lat="47" lon="8"/>
                <rtept lat="48" lon="9"/>
            </rte>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(1);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Valid");
    }

    [Test]
    public async Task ParseGpx_TrackOnly_ImportsAsSimplifiedRoute()
    {
        // Waterway Guide-style export: a single <trk>, no <rte>/<wpt>.
        // Segment 1 is a dense straight run (100 pts along a meridian);
        // segment 2 holds only the point after a 90-degree turn, so the
        // corner exists only if the segments are joined. RDP must
        // collapse the straight to its ends and keep the corner.
        // Coordinates are formatted invariantly: under de-DE "{x:F4}"
        // would write "47,0099" and the importer would (correctly)
        // reject every point.
        var pts = string.Join("\n", Enumerable.Range(0, 100)
            .Select(i => FormattableString.Invariant(
                $"<trkpt lat=\"{47 + i * 0.0001:F4}\" lon=\"8.0000\"><time>2026-06-01T10:00:00Z</time></trkpt>")));
        var gpx = $"""
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <trk><name>Passage</name><desc>From the guide</desc>
                <trkseg>{pts}</trkseg>
                <trkseg><trkpt lat="47.0099" lon="8.0100"/></trkseg>
            </trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(1);
        var r = result.Routes[0];
        await Assert.That(r.Name).IsEqualTo("Passage");
        await Assert.That(r.Description).IsEqualTo("From the guide");
        await Assert.That(r.CoordsLatLon.Length).IsEqualTo(3);
        await Assert.That(r.CoordsLatLon[0]).IsEquivalentTo(new[] { 47.0, 8.0 });
        await Assert.That(r.CoordsLatLon[1]).IsEquivalentTo(new[] { 47.0099, 8.0 });
        await Assert.That(r.CoordsLatLon[2]).IsEquivalentTo(new[] { 47.0099, 8.01 });
        await Assert.That(result.TotalCount).IsEqualTo(1);
    }

    [Test]
    public async Task ParseGpx_Track_UsesTenMetreTolerance()
    {
        // Two 3-point tracks along 8E at ~47N, each with the middle
        // point pushed east: 0.0000659 deg ~ 5 m (dropped),
        // 0.0001976 deg ~ 15 m (kept). Exactly collinear input would
        // collapse at any tolerance, so this pins the 10 m value.
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <trk><name>Five</name><trkseg>
                <trkpt lat="47.000" lon="8.0"/>
                <trkpt lat="47.001" lon="8.0000659"/>
                <trkpt lat="47.002" lon="8.0"/>
            </trkseg></trk>
            <trk><name>Fifteen</name><trkseg>
                <trkpt lat="47.000" lon="8.0"/>
                <trkpt lat="47.001" lon="8.0001976"/>
                <trkpt lat="47.002" lon="8.0"/>
            </trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(2);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Five");
        await Assert.That(result.Routes[0].CoordsLatLon.Length).IsEqualTo(2);
        await Assert.That(result.Routes[1].Name).IsEqualTo("Fifteen");
        await Assert.That(result.Routes[1].CoordsLatLon.Length).IsEqualTo(3);
    }

    [Test]
    public async Task ParseGpx_TrackAndWaypoints_BothImported()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <wpt lat="47.5" lon="8.5"><name>Anchorage</name></wpt>
            <trk><name>Passage</name><trkseg>
                <trkpt lat="47" lon="8"/><trkpt lat="48" lon="9"/>
            </trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(1);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Passage");
        await Assert.That(result.Waypoints.Count).IsEqualTo(1);
        await Assert.That(result.Waypoints[0].Name).IsEqualTo("Anchorage");
    }

    [Test]
    public async Task ParseGpx_EmptyRouteStubPlusTrack_ImportsTrack()
    {
        // The track is skipped only when the file has a *usable* route;
        // an empty <rte/> header stub must not hide the track.
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <rte><name>Stub</name></rte>
            <trk><name>Passage</name><trkseg>
                <trkpt lat="47" lon="8"/><trkpt lat="48" lon="9"/>
            </trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(1);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Passage");
        await Assert.That(result.IgnoredTracks).IsEqualTo(0);
    }

    [Test]
    public async Task ParseGpx_MultipleTracks_ImportInDocumentOrder()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <trk><name>Day 1</name><trkseg><trkpt lat="47" lon="8"/><trkpt lat="48" lon="9"/></trkseg></trk>
            <trk><name>Day 2</name><trkseg><trkpt lat="48" lon="9"/><trkpt lat="49" lon="10"/></trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(2);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Day 1");
        await Assert.That(result.Routes[1].Name).IsEqualTo("Day 2");
    }

    [Test]
    public async Task ParseGpx_NamelessOrBlankNamedTrack_FallsBackToDefault()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <trk><trkseg><trkpt lat="47" lon="8"/><trkpt lat="48" lon="9"/></trkseg></trk>
            <trk><name>  </name><desc/><trkseg><trkpt lat="47" lon="8"/><trkpt lat="48" lon="9"/></trkseg></trk>
            <rte><name/><rtept lat="47" lon="8"/><rtept lat="48" lon="9"/></rte>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        // The (usable) route means tracks are ignored here; check the
        // route fallback, then the track fallback without the route.
        await Assert.That(result.Routes.Count).IsEqualTo(1);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Imported route");

        var tracksOnly = ResourceImporter.ParseGpx(gpx.Replace(
            "<rte><name/><rtept lat=\"47\" lon=\"8\"/><rtept lat=\"48\" lon=\"9\"/></rte>", ""));
        await Assert.That(tracksOnly.Routes.Count).IsEqualTo(2);
        await Assert.That(tracksOnly.Routes[0].Name).IsEqualTo("Imported track");
        await Assert.That(tracksOnly.Routes[1].Name).IsEqualTo("Imported track");
        await Assert.That(tracksOnly.Routes[1].Description).IsNull();
    }

    [Test]
    public async Task ParseGpx_Gpx10Namespace_ImportsTrackRouteAndWaypoint()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/0" version="1.0" creator="GPSBabel">
            <wpt lat="47.5" lon="8.5"><name>WP</name></wpt>
            <trk><name>Old logger</name><trkseg>
                <trkpt lat="47" lon="8"/><trkpt lat="48" lon="9"/>
            </trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(1);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Old logger");
        await Assert.That(result.Waypoints.Count).IsEqualTo(1);

        var withRoute = ResourceImporter.ParseGpx(
            """<gpx xmlns="http://www.topografix.com/GPX/1/0" version="1.0"><rte><name>R</name><rtept lat="47" lon="8"/><rtept lat="48" lon="9"/></rte></gpx>""");
        await Assert.That(withRoute.Routes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ParseGpx_NoNamespace_StillParses()
    {
        var result = ResourceImporter.ParseGpx(
            """<gpx version="1.1"><trk><trkseg><trkpt lat="47" lon="8"/><trkpt lat="48" lon="9"/></trkseg></trk></gpx>""");
        await Assert.That(result.Routes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ParseGpx_TrackWithFewerThanTwoPoints_IsSkipped()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <trk><name>Stub</name><trkseg><trkpt lat="47" lon="8"/></trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ParseGpx_RouteAndTrack_TrackIgnored()
    {
        // Exporters that write both usually describe the same passage
        // twice; importing both would create a duplicate route.
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <rte><name>Planned</name><rtept lat="47" lon="8"/><rtept lat="48" lon="9"/></rte>
            <trk><name>Recorded</name><trkseg>
                <trkpt lat="47" lon="8"/><trkpt lat="48" lon="9"/>
            </trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(1);
        await Assert.That(result.Routes[0].Name).IsEqualTo("Planned");
        await Assert.That(result.IgnoredTracks).IsEqualTo(1);
    }

    // ---------------- GeoJSON parsing ------------------------------

    [Test]
    public async Task ParseGeoJson_LineString_ImportsAsRoute()
    {
        var json = """
        { "type": "Feature",
          "properties": { "name": "Passage", "description": "two legs" },
          "geometry": { "type": "LineString",
                        "coordinates": [[8.5, 47.4], [8.6, 47.5]] } }
        """;
        var r = ResourceImporter.ParseGeoJson(json);

        await Assert.That(r.Routes.Count).IsEqualTo(1);
        await Assert.That(r.Routes[0].Name).IsEqualTo("Passage");
        await Assert.That(r.Routes[0].Description).IsEqualTo("two legs");
        // GeoJSON [lon, lat] -> Leaflet [lat, lon].
        await Assert.That(r.Routes[0].CoordsLatLon[0][0]).IsEqualTo(47.4);
        await Assert.That(r.Routes[0].CoordsLatLon[0][1]).IsEqualTo(8.5);
    }

    [Test]
    public async Task ParseGeoJson_PointWithTitle_ImportsAsNote()
    {
        // ResourceExporter emits Notes with a `title` field (NOT
        // `name`). Round-trip: a Point with title comes back as a
        // Note, not a Waypoint.
        var json = """
        { "type": "Feature",
          "properties": { "title": "Anchorage notes",
                          "description": "Good holding" },
          "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } }
        """;
        var r = ResourceImporter.ParseGeoJson(json);

        await Assert.That(r.Notes.Count).IsEqualTo(1);
        await Assert.That(r.Waypoints.Count).IsEqualTo(0);
        await Assert.That(r.Notes[0].Title).IsEqualTo("Anchorage notes");
        await Assert.That(r.Notes[0].Description).IsEqualTo("Good holding");
        await Assert.That(r.Notes[0].Lat).IsEqualTo(47.4);
        await Assert.That(r.Notes[0].Lon).IsEqualTo(8.5);
    }

    [Test]
    public async Task ParseGeoJson_PointWithName_ImportsAsWaypoint()
    {
        var json = """
        { "type": "Feature",
          "properties": { "name": "Marker A" },
          "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } }
        """;
        var r = ResourceImporter.ParseGeoJson(json);

        await Assert.That(r.Waypoints.Count).IsEqualTo(1);
        await Assert.That(r.Notes.Count).IsEqualTo(0);
        await Assert.That(r.Waypoints[0].Name).IsEqualTo("Marker A");
        await Assert.That(r.Waypoints[0].Lat).IsEqualTo(47.4);
    }

    [Test]
    public async Task ParseGeoJson_Polygon_ImportsAsRegion()
    {
        var json = """
        { "type": "Feature",
          "properties": { "name": "Restricted" },
          "geometry": { "type": "Polygon", "coordinates":
            [[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.5],[8.5,47.4]]]
          } }
        """;
        var r = ResourceImporter.ParseGeoJson(json);

        await Assert.That(r.Regions.Count).IsEqualTo(1);
        await Assert.That(r.Regions[0].Name).IsEqualTo("Restricted");
        // [lon, lat] -> [lat, lon]
        await Assert.That(r.Regions[0].RingLatLon[0][0]).IsEqualTo(47.4);
        await Assert.That(r.Regions[0].RingLatLon[0][1]).IsEqualTo(8.5);
    }

    [Test]
    public async Task ParseGeoJson_FeatureCollection_DispatchesAllFeatures()
    {
        var json = """
        { "type": "FeatureCollection", "features": [
          { "type": "Feature",
            "properties": { "name": "Passage" },
            "geometry": { "type": "LineString",
                          "coordinates": [[8.5,47.4],[8.6,47.5]] } },
          { "type": "Feature",
            "properties": { "name": "Marker" },
            "geometry": { "type": "Point", "coordinates": [8.5,47.4] } },
          { "type": "Feature",
            "properties": { "title": "Notes" },
            "geometry": { "type": "Point", "coordinates": [8.6,47.5] } }
        ]}
        """;
        var r = ResourceImporter.ParseGeoJson(json);

        await Assert.That(r.Routes.Count).IsEqualTo(1);
        await Assert.That(r.Waypoints.Count).IsEqualTo(1);
        await Assert.That(r.Notes.Count).IsEqualTo(1);
        await Assert.That(r.TotalCount).IsEqualTo(3);
    }

    [Test]
    public async Task ParseGeoJson_MultiPolygon_SuffixesShards()
    {
        // MultiPolygon with two outer rings -> two regions, named
        // "Group" and "Group 2" so the helm sees them as distinct
        // rows on the Regions tab.
        var json = """
        { "type": "Feature",
          "properties": { "name": "Group" },
          "geometry": { "type": "MultiPolygon", "coordinates": [
            [[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]],
            [[[9.0,48.0],[9.1,48.0],[9.1,48.1],[9.0,48.0]]]
          ]}}
        """;
        var r = ResourceImporter.ParseGeoJson(json);

        await Assert.That(r.Regions.Count).IsEqualTo(2);
        await Assert.That(r.Regions[0].Name).IsEqualTo("Group");
        await Assert.That(r.Regions[1].Name).IsEqualTo("Group 2");
    }

    // ---------------- Auto-detect Parse ---------------------------

    [Test]
    public async Task Parse_AutoDetectsGpx()
    {
        var content = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <wpt lat="47.4" lon="8.5"><name>Mark</name></wpt>
        </gpx>
        """;
        var r = ResourceImporter.Parse(content);
        await Assert.That(r.Waypoints.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Parse_AutoDetectsGeoJson()
    {
        var content = """
        { "type": "Feature",
          "properties": { "name": "Mark" },
          "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } }
        """;
        var r = ResourceImporter.Parse(content);
        await Assert.That(r.Waypoints.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Parse_UnknownFormat_Throws()
    {
        await Assert.That(() => ResourceImporter.Parse("not a file"))
            .Throws<FormatException>();
    }
}
