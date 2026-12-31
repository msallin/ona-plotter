using System.Globalization;
using OnaPlotter.Models;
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
    [Arguments("<?xml version=\"1.0\"?><gpx />", ImportFormat.Gpx)]
    [Arguments("  {\"type\":\"Feature\"}", ImportFormat.GeoJson)]
    [Arguments("[{\"type\":\"Feature\"}]", ImportFormat.GeoJson)]
    [Arguments("", null)]
    [Arguments("   ", null)]
    [Arguments("hello", null)]
    public async Task DetectFormat_GoesByTheFirstCharacter(string text, ImportFormat? expected)
    {
        await Assert.That(ResourceImporter.DetectFormat(text)).IsEqualTo(expected);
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
        // Coordinates are formatted invariantly so the fixture does not
        // depend on the test machine's culture.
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
            <trk><name>Empty</name></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);
        await Assert.That(result.Routes.Count).IsEqualTo(0);
        // A track with no point at all has nothing to tell of.
        await Assert.That(result.Unusable.Single().Item).IsEqualTo("track 'Stub'");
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

    // ---------------- GPX coordinates -----------------------------

    /// <summary>PredictWind-style route as the Offshore app writes it on a
    /// device set to a German / Swiss region: decimal-comma coordinates and
    /// comma-laden point names. <paramref name="sep"/> is the decimal
    /// separator written into lat / lon.</summary>
    internal static string PredictWindGpx(string sep) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1" creator="PredictWind">
          <rte>
            <name>Charleston - Bermuda ECMWF</name>
            <rtept lat="32{sep}23809" lon="-80{sep}63417"><name>20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009</name></rtept>
            <rtept lat="32{sep}30120" lon="-80{sep}41007"><name>20261215-1700-TWS14,2-TWD210-TWA70S-Pres1008</name></rtept>
            <rtept lat="32{sep}35501" lon="-80{sep}19955"><name>20261215-1800-TWS15-TWD212-TWA74P-Pres1008</name></rtept>
          </rte>
        </gpx>
        """;

    [Test]
    [Arguments(".")]
    [Arguments(",")] // PredictWind Offshore on a de-CH device: lat="32,23809"
    public async Task ParseGpx_DecimalDotOrComma_ImportsRoute(string separator)
    {
        var result = ResourceImporter.ParseGpx(PredictWindGpx(separator));

        await Assert.That(result.Routes.Count).IsEqualTo(1);
        var r = result.Routes[0];
        await Assert.That(r.Name).IsEqualTo("Charleston - Bermuda ECMWF");
        await Assert.That(r.CoordsLatLon.Length).IsEqualTo(3);
        await Assert.That(r.CoordsLatLon[0]).IsEquivalentTo(new[] { 32.23809, -80.63417 });
        await Assert.That(r.CoordsLatLon[2]).IsEquivalentTo(new[] { 32.35501, -80.19955 });
    }

    [Test]
    public async Task ParseGpx_DecimalComma_WaypointAndTrack()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <wpt lat="47,5" lon="-8,25"><name>Comma buoy</name></wpt>
            <trk><name>Logged</name><trkseg>
                <trkpt lat="47,0" lon="8,0"/>
                <trkpt lat="47,1" lon="8,1"/>
            </trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);

        await Assert.That(result.Waypoints.Count).IsEqualTo(1);
        await Assert.That(result.Waypoints[0].Lat).IsEqualTo(47.5);
        await Assert.That(result.Waypoints[0].Lon).IsEqualTo(-8.25);
        await Assert.That(result.Routes.Count).IsEqualTo(1);
        await Assert.That(result.Routes[0].CoordsLatLon).IsEquivalentTo(new[] { new[] { 47.0, 8.0 }, new[] { 47.1, 8.1 } });
    }

    [Test]
    public async Task ParseGpx_MixedDotAndCommaPoints_AllImported()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <rte><name>Mixed</name>
                <rtept lat="47.4" lon="8,5"/>
                <rtept lat="47,5" lon="8.6"/>
                <rtept lat="47" lon="8"/>
            </rte>
        </gpx>
        """;
        var r = ResourceImporter.ParseGpx(gpx).Routes.Single();

        await Assert.That(r.CoordsLatLon).IsEquivalentTo(new[] { new[] { 47.4, 8.5 }, new[] { 47.5, 8.6 }, new[] { 47.0, 8.0 } });
    }

    [Test]
    public async Task ParseGpx_CommaInNamesAndDescriptions_IsNotRewritten()
    {
        // Only lat / lon attributes take the decimal-comma fallback.
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <wpt lat="47,4" lon="8,5"><name>TWS13,9</name><desc>Gust 22,5 kn</desc></wpt>
            <rte><name>Leg 1,2</name><desc>Dist 12,4 nm</desc>
                <rtept lat="47,4" lon="8,5"/><rtept lat="47,5" lon="8,6"/>
            </rte>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);

        await Assert.That(result.Waypoints[0].Name).IsEqualTo("TWS13,9");
        await Assert.That(result.Waypoints[0].Description).IsEqualTo("Gust 22,5 kn");
        await Assert.That(result.Routes[0].Name).IsEqualTo("Leg 1,2");
        await Assert.That(result.Routes[0].Description).IsEqualTo("Dist 12,4 nm");
    }

    [Test]
    public async Task ARouteAcrossTheAntimeridian_GoesTheShortWay()
    {
        var gpx = ResourceImporter.ParseGpx("""
            <gpx xmlns="http://www.topografix.com/GPX/1/1">
                <rte><rtept lat="-17" lon="179"/><rtept lat="-18" lon="-179"/><rtept lat="-19" lon="-178"/><rtept lat="-18" lon="179.5"/></rte>
            </gpx>
            """);
        var track = ResourceImporter.ParseGpx("""
            <gpx xmlns="http://www.topografix.com/GPX/1/1">
                <trk><trkseg><trkpt lat="-17" lon="-179"/><trkpt lat="-18" lon="179"/></trkseg></trk>
            </gpx>
            """);
        var geoJson = ResourceImporter.ParseGeoJson("""
            { "type": "Feature", "geometry": { "type": "LineString", "coordinates": [[179,-17],[-179,-18]] } }
            """);

        static double[] Longitudes(ImportResult r) => [.. r.Routes.Single().CoordsLatLon.Select(p => p[1])];
        await Assert.That(Longitudes(gpx)).IsEquivalentTo([179.0, 181, 182, 179.5]);
        await Assert.That(Longitudes(track)).IsEquivalentTo([-179.0, -181]);
        await Assert.That(Longitudes(geoJson)).IsEquivalentTo([179.0, 181]);
    }

    [Test]
    public async Task ParseGpx_WhatIsNotOnTheChart_IsLeftOut_AndSaidSo()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <wpt lat="999" lon="-999"><name>Outlandish</name></wpt>
            <wpt lat="47" lon="181"/>
            <wpt lon="-123.0"><name>NoLat</name></wpt>
            <wpt lat="-90" lon="180"><name>Edge</name></wpt>
            <rte><name>Stub</name></rte>
            <rte><name>Short</name><rtept lat="47" lon="8"/></rte>
            <rte><name>Gap</name>
                <rtept lat="47" lon="8"/><rtept lat="91" lon="8"/><rtept lat="48" lon="9"/>
            </rte>
            <rte><name>Typo</name>
                <rtept lat="47" lon="8"/><rtept lat="not-a-number" lon="8"/><rtept lat="48" lon="9"/>
            </rte>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);

        await Assert.That(result.Waypoints.Single().Name).IsEqualTo("Edge");
        await Assert.That(result.Routes.Count).IsEqualTo(0);
        await Assert.That(string.Join("\n", result.Unusable.Select(u => $"{u.Item}: {u.Reason}"))).IsEqualTo("""
            route 'Short': it has fewer than 2 points on the chart
            route 'Gap': a waypoint of it is missing its position or not on the chart
            route 'Typo': a waypoint of it is missing its position or not on the chart
            waypoint 'Outlandish': its position is missing or not on the chart
            waypoint 'Imported waypoint': its position is missing or not on the chart
            waypoint 'NoLat': its position is missing or not on the chart
            """);
    }

    [Test]
    public async Task ParseGpx_ATrack_GoesOnWithoutAFixThatIsNotOnTheChart()
    {
        // Like over a gap in the recording; how many were left out is told.
        var gpx = """
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <trk><name>Day</name><trkseg>
                <trkpt lat="47" lon="8"/><trkpt lat="95" lon="8"/><trkpt lat="48" lon="9"/>
            </trkseg></trk>
            <trk><name>Dead</name><trkseg><trkpt lat="47" lon="8"/><trkpt lat="x" lon="8"/></trkseg></trk>
        </gpx>
        """;
        var result = ResourceImporter.ParseGpx(gpx);

        await Assert.That(result.Routes.Single().CoordsLatLon.Length).IsEqualTo(2);
        await Assert.That(result.LostTrackFixes).IsEqualTo(1);
        await Assert.That(result.Unusable.Single().Item).IsEqualTo("track 'Dead'");
    }

    [Test]
    public async Task ParseGpx_CleanFile_IgnoresCurrentCulture()
    {
        // A de-CH device must read "47.390933" as 47.39, not fail or
        // read 47390933.
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-CH");
            var gpx = """
            <?xml version="1.0"?>
            <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
                <wpt lat="47.390933" lon="8.123456"><name>Precise</name></wpt>
                <rte><name>R</name><rtept lat="47.4" lon="8.5"/><rtept lat="47.5" lon="8.6"/></rte>
            </gpx>
            """;
            var result = ResourceImporter.ParseGpx(gpx);

            await Assert.That(result.Waypoints[0].Lat).IsEqualTo(47.390933);
            await Assert.That(result.Waypoints[0].Lon).IsEqualTo(8.123456);
            await Assert.That(result.Routes[0].CoordsLatLon[1]).IsEquivalentTo(new[] { 47.5, 8.6 });
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Test]
    [Arguments("32.5", 90.0, 32.5)]
    [Arguments("32,5", 90.0, 32.5)]
    [Arguments("+32,5", 90.0, 32.5)]
    [Arguments("-32,5", 90.0, -32.5)]
    [Arguments(" 32,5 ", 90.0, 32.5)]
    [Arguments("0", 90.0, 0.0)]
    [Arguments("90", 90.0, 90.0)]
    [Arguments("-90", 90.0, -90.0)]
    [Arguments("90,0", 90.0, 90.0)]
    [Arguments("180", 180.0, 180.0)]
    [Arguments("-180,0", 180.0, -180.0)]
    [Arguments("1e1", 90.0, 10.0)]
    public async Task TryParseGpxCoordinate_Accepts(string raw, double limit, double expected)
    {
        var ok = ResourceImporter.TryParseGpxCoordinate(raw, limit, out var value);
        await Assert.That(ok).IsTrue();
        await Assert.That(value).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null, 90.0)]
    [Arguments("", 90.0)]
    [Arguments(" ", 90.0)]
    [Arguments(",", 90.0)]
    [Arguments(",5", 90.0)]
    [Arguments("5,", 90.0)]
    [Arguments("1,234,5", 90.0)]
    [Arguments("1.234,5", 90.0)]
    [Arguments("3,2E1", 90.0)]
    [Arguments("NaN", 90.0)]
    [Arguments("Infinity", 90.0)]
    [Arguments("-Infinity", 180.0)]
    [Arguments("0x1A", 90.0)]
    [Arguments("abc", 90.0)]
    [Arguments("90.0000001", 90.0)]
    [Arguments("-90,0000001", 90.0)]
    [Arguments("180,5", 180.0)]
    [Arguments("91", 90.0)]
    public async Task TryParseGpxCoordinate_Rejects(string? raw, double limit)
    {
        var ok = ResourceImporter.TryParseGpxCoordinate(raw, limit, out _);
        await Assert.That(ok).IsFalse();
    }

    // ---------------- GPX route point names ------------------------

    [Test]
    public async Task ParseGpx_PredictWindRoute_PointNamesBecomeDecodedDescriptions()
    {
        // Use case: PredictWind Offshore ECMWF route export on a de-CH
        // device. Point names carry the forecast for each waypoint.
        var r = ResourceImporter.ParseGpx(PredictWindGpx(",")).Routes.Single();

        await Assert.That(r.PointMeta).IsNotNull();
        await Assert.That(r.PointMeta!.Length).IsEqualTo(r.CoordsLatLon.Length);
        await Assert.That(r.PointMeta[0]).IsEqualTo(new RoutePointMeta(null,
            "2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa"));
        await Assert.That(r.PointMeta[2]).IsEqualTo(new RoutePointMeta(null,
            "2026-12-15 18:00 · TWS 15 kn · TWD 212° · TWA 74° P · 1008 hPa"));
    }

    [Test]
    public async Task ParseGpx_RteptNamesAndDescs_MapToPointDescriptions()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <rte><name>R</name>
                <rtept lat="47.0" lon="8.0"><name>Buoy A</name></rtept>
                <rtept lat="47.1" lon="8.1"/>
                <rtept lat="47.2" lon="8.2"><name>Buoy B</name><desc>red can</desc></rtept>
                <rtept lat="47.3" lon="8.3"><desc>only desc</desc></rtept>
                <rtept lat="47.4" lon="8.4"><name>Same</name><desc>Same</desc></rtept>
                <rtept lat="47.5" lon="8.5"><name>  </name></rtept>
            </rte>
        </gpx>
        """;
        var meta = ResourceImporter.ParseGpx(gpx).Routes.Single().PointMeta!;

        await Assert.That(meta.Length).IsEqualTo(6);
        await Assert.That(meta[0]).IsEqualTo(new RoutePointMeta(null, "Buoy A"));
        await Assert.That(meta[1]).IsNull();
        await Assert.That(meta[2]).IsEqualTo(new RoutePointMeta(null, "Buoy B · red can"));
        await Assert.That(meta[3]).IsEqualTo(new RoutePointMeta(null, "only desc"));
        await Assert.That(meta[4]).IsEqualTo(new RoutePointMeta(null, "Same"));
        await Assert.That(meta[5]).IsNull();
    }

    [Test]
    public async Task ParseGpx_RteptWithoutNames_PointMetaIsNull()
    {
        // Files without per-point text keep today's exact API body.
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <rte><name>R</name><rtept lat="47" lon="8"/><rtept lat="48" lon="9"><name> </name></rtept></rte>
        </gpx>
        """;
        await Assert.That(ResourceImporter.ParseGpx(gpx).Routes.Single().PointMeta).IsNull();
    }

    [Test]
    public async Task ParseGpx_NumberedRteptNames_PointMetaIsNull()
    {
        // Planner that numbers its route points: no description worth
        // keeping, so the route body is the same as for a file without
        // point names.
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <rte><name>R</name>
                <rtept lat="47" lon="8"><name>WP1</name></rtept>
                <rtept lat="48" lon="9"><name>wp02</name></rtept>
                <rtept lat="49" lon="10"><name>003</name></rtept>
                <rtept lat="50" lon="11"><name>4</name><desc>4</desc></rtept>
            </rte>
        </gpx>
        """;
        var route = ResourceImporter.ParseGpx(gpx).Routes.Single();
        await Assert.That(route.PointMeta).IsNull();

        // Same route body as a file without point names.
        string Body(RoutePointMeta?[]? meta) => System.Text.Json.JsonSerializer.Serialize(
            OnaPlotter.Utilities.GeoJsonBuilder.RouteFeatureBody("R", new System.Text.Json.Nodes.JsonObject { ["type"] = "LineString" }, 4, 1000, null, meta));
        await Assert.That(Body(route.PointMeta)).IsEqualTo(Body(null));
    }

    [Test]
    public async Task ParseGpx_NumberedRteptName_DescriptionStillKept()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <rte><name>R</name>
                <rtept lat="47" lon="8"><name>003</name><desc>Buoy A</desc></rtept>
                <rtept lat="48" lon="9"><name>WP4</name></rtept>
                <rtept lat="49" lon="10"><name>WP 5</name></rtept>
                <rtept lat="50" lon="11"><name>3a</name></rtept>
            </rte>
        </gpx>
        """;
        var meta = ResourceImporter.ParseGpx(gpx).Routes.Single().PointMeta!;

        await Assert.That(meta[0]).IsEqualTo(new RoutePointMeta(null, "Buoy A"));
        await Assert.That(meta[1]).IsNull();
        // Not bare numbers: kept as written.
        await Assert.That(meta[2]).IsEqualTo(new RoutePointMeta(null, "WP 5"));
        await Assert.That(meta[3]).IsEqualTo(new RoutePointMeta(null, "3a"));
    }

    [Test]
    public async Task ParseGpx_Wpt_PredictWindName_KeptAsName_DecodedAsDescription()
    {
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <wpt lat="32,2" lon="-80,6"><name>20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009</name></wpt>
            <wpt lat="32,3" lon="-80,5"><name>20261215-1700-TWS14,2-TWD210-TWA70S-Pres1008</name><desc>own note</desc></wpt>
            <wpt lat="32,4" lon="-80,4"><name>Buoy</name></wpt>
        </gpx>
        """;
        var w = ResourceImporter.ParseGpx(gpx).Waypoints;

        await Assert.That(w[0].Name).IsEqualTo("20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009");
        await Assert.That(w[0].Description).IsEqualTo("2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa");
        await Assert.That(w[1].Description).IsEqualTo("own note");
        await Assert.That(w[2].Description).IsNull();
    }

    [Test]
    public async Task ParseGpx_Track_HasNoPointMeta()
    {
        // Tracks are thinned, so per-point indices don't survive.
        var gpx = """
        <?xml version="1.0"?>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1">
            <trk><name>T</name><trkseg>
                <trkpt lat="47" lon="8"><name>a</name></trkpt><trkpt lat="48" lon="9"><name>b</name></trkpt>
            </trkseg></trk>
        </gpx>
        """;
        await Assert.That(ResourceImporter.ParseGpx(gpx).Routes.Single().PointMeta).IsNull();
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
        // GeoJSON [lon, lat] -> [lat, lon].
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
    [Arguments("""{ "title": "", "description": "" }""", "Imported note")]
    [Arguments("""{ "title": " ", "name": "" }""", "Imported note")]
    [Arguments("""{ "Title": "Fuel" }""", "Fuel")]
    public async Task ParseGeoJson_PointWithATitle_AlsoABlankOne_IsANote(string properties, string title)
    {
        var parsed = ResourceImporter.ParseGeoJson($$"""
            { "type": "Feature", "properties": {{properties}}, "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } }
            """);

        await Assert.That(parsed.Notes.Single().Title).IsEqualTo(title);
        await Assert.That(parsed.Waypoints).IsEmpty();
    }

    [Test]
    public async Task ParseGeoJson_ABlankTitleBesideAName_IsAWaypoint()
    {
        var parsed = ResourceImporter.ParseGeoJson("""
            { "type": "Feature", "properties": { "title": "", "name": "Buoy" },
              "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } }
            """);

        await Assert.That(parsed.Waypoints.Single().Name).IsEqualTo("Buoy");
        await Assert.That(parsed.Notes).IsEmpty();
    }

    [Test]
    public async Task ParseGeoJson_NamesInAnyCase_AreRead()
    {
        var parsed = ResourceImporter.ParseGeoJson("""
            { "Type": "FeatureCollection", "Features": [ { "Type": "Feature",
              "Properties": { "Name": "Leg", "Description": "out", "CoordinatesMeta": [ { "Name": "Buoy A" }, { "Description": "red" } ] },
              "Geometry": { "Type": "LineString", "Coordinates": [[8.5, 47.4], [8.6, 47.5]] } } ] }
            """);

        var route = parsed.Routes.Single();
        await Assert.That((route.Name, route.Description)).IsEqualTo(("Leg", "out"));
        await Assert.That(route.PointMeta!.Select(m => (m?.Name, m?.Description))).IsEquivalentTo(
            new (string?, string?)[] { ("Buoy A", null), (null, "red") });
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

    [Test]
    public async Task ParseGeoJson_ARegionWithSeveralFlawedRings_IsListedOnce()
    {
        var parsed = ResourceImporter.ParseGeoJson("""
            { "type": "Feature", "properties": { "name": "Shoals" }, "geometry": { "type": "MultiPolygon", "coordinates": [
              [[[8.5, 47.4], [8.6, 47.4]]],
              [[[8.5, 47.4], [8.6, 47.4], [8.6, 47.5]]],
              [[[9.5, 47.4], [9.6, 47.4]]] ] } }
            """);

        await Assert.That(parsed.Regions.Single().Name).IsEqualTo("Shoals");
        await Assert.That(parsed.Unusable.Single()).IsEqualTo(
            new UnusableItem("region 'Shoals'", "2 of its outlines are not ones the chart can show"));
    }

    [Test]
    public async Task ParseGeoJson_WhatHasNoName_GetsOne()
    {
        var parsed = ResourceImporter.ParseGeoJson("""
            [ { "type": "Feature", "geometry": { "type": "LineString", "coordinates": [[8.5, 47.4], [8.6, 47.5]] } },
              { "type": "Feature", "geometry": { "type": "Polygon", "coordinates": [[[8.5, 47.4], [8.6, 47.4], [8.6, 47.5]]] } },
              { "type": "Feature", "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } } ]
            """);

        await Assert.That((parsed.Routes.Single().Name, parsed.Regions.Single().Name, parsed.Waypoints.Single().Name))
            .IsEqualTo(("Imported route", "Imported region", "Imported waypoint"));
        await Assert.That((parsed.TotalCount, parsed.Unusable.Count)).IsEqualTo((3, 0));
    }

    [Test]
    public async Task ParseGeoJson_AFeatureWithAMemberCalledFeatures_IsReadAsTheFeature()
    {
        var parsed = ResourceImporter.ParseGeoJson(
            """{ "type": "Feature", "features": [], "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } }""");

        await Assert.That(parsed.Waypoints.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("[[8.5, 47.4]]", "it has fewer than 2 points on the chart")]
    [Arguments("\"here\"", "a waypoint of it is missing its position or not on the chart")]
    public async Task ParseGeoJson_ALineThatIsNone_IsLeftOut_AndSaidSo(string coordinates, string reason)
    {
        var parsed = ResourceImporter.ParseGeoJson(
            $$$"""{ "type": "Feature", "geometry": { "type": "LineString", "coordinates": {{{coordinates}}} } }""");

        await Assert.That(parsed.Routes).IsEmpty();
        await Assert.That(parsed.Unusable.Single()).IsEqualTo(new UnusableItem("route 'Imported route'", reason));
    }

    [Test]
    [Arguments("42")]
    [Arguments("\"a string\"")]
    public async Task ParseGeoJson_ARootThatHoldsNoFeatures_Throws(string json)
    {
        await Assert.That(() => ResourceImporter.ParseGeoJson(json)).Throws<FormatException>();
    }

    // ---------------- Auto-detect Parse ---------------------------

    [Test]
    [Arguments("""<gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1"><wpt lat="47.4" lon="8.5"/></gpx>""")]
    [Arguments("""{ "type": "Feature", "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } }""")]
    public async Task Parse_AutoDetectsTheFormat(string content) =>
        await Assert.That(ResourceImporter.Parse(content).Waypoints.Count).IsEqualTo(1);

    [Test]
    [Arguments("not a file")]
    [Arguments("")]
    [Arguments(" \r\n\t")]
    public async Task Parse_UnknownFormat_Throws(string content)
    {
        await Assert.That(() => ResourceImporter.Parse(content))
            .Throws<FormatException>();
    }

    // ---------------- GeoJSON coordinatesMeta -------------------------

    private static string LineStringWithMeta(string coordinates, string coordinatesMeta) => $$$"""
        {"type":"Feature","properties":{"name":"R","coordinatesMeta":{{{coordinatesMeta}}}},
         "geometry":{"type":"LineString","coordinates":{{{coordinates}}}}}
        """;

    [Test]
    public async Task ParseGeoJson_CoordinatesMeta_ReadIntoPointMeta()
    {
        var r = ResourceImporter.ParseGeoJson(LineStringWithMeta(
            "[[8.1,47.1],[8.2,47.2],[8.3,47.3]]",
            """[{"name":"Buoy A","description":"red can"},{"name":"WP2"},{"name":"wp3","description":"Reef"}]""")).Routes.Single();

        await Assert.That(r.PointMeta!.Length).IsEqualTo(3);
        await Assert.That(r.PointMeta[0]).IsEqualTo(new RoutePointMeta("Buoy A", "red can"));
        // Numbered names are left to the chart's numbering.
        await Assert.That(r.PointMeta[1]).IsNull();
        await Assert.That(r.PointMeta[2]).IsEqualTo(new RoutePointMeta(null, "Reef"));
    }

    [Test]
    [Arguments("""[{"description":"a"}]""")]                          // shorter than the coordinates
    [Arguments("""[{"description":"a"},{},{},{}]""")]                 // longer
    [Arguments("""{"description":"a"}""")]                            // not an array
    [Arguments("\"WP1\"")]                                          // a string
    [Arguments("null")]
    [Arguments("[5, {\"name\":7}, {\"description\":\"  \"}]")]  // malformed / blank entries only
    [Arguments("[{\"name\":\"WP1\"},{\"name\":\"wp2\"},{\"name\":\"WP3\"}]")] // generic names only
    public async Task ParseGeoJson_UnusableCoordinatesMeta_IgnoredNotThrown(string coordinatesMeta)
    {
        var r = ResourceImporter.ParseGeoJson(LineStringWithMeta(
            "[[8.1,47.1],[8.2,47.2],[8.3,47.3]]", coordinatesMeta)).Routes.Single();

        await Assert.That(r.CoordsLatLon.Length).IsEqualTo(3);
        await Assert.That(r.PointMeta).IsNull();
    }

    [Test]
    public async Task ParseGeoJson_MalformedEntryAmongGoodOnes_ReadsAsNull()
    {
        var r = ResourceImporter.ParseGeoJson(LineStringWithMeta(
            "[[8.1,47.1],[8.2,47.2],[8.3,47.3]]",
            """[5, {"name":7,"description":"b"}, {"href":"/resources/waypoints/x"}]""")).Routes.Single();

        await Assert.That(r.PointMeta!.Length).IsEqualTo(3);
        await Assert.That(r.PointMeta[0]).IsNull();
        await Assert.That(r.PointMeta[1]).IsEqualTo(new RoutePointMeta(null, "b"));
        await Assert.That(r.PointMeta[2]).IsNull();
    }

    [Test]
    public async Task ParseGpx_OwnExport_CustomNameKeptAsName_DescVerbatim()
    {
        // creator="OnaPlotter": rtept name is the stored point name and
        // desc the stored description; a PredictWind-shaped desc is not
        // decoded, a numbered name is dropped.
        const string gpx = """
            <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1" creator="OnaPlotter">
              <rte>
                <rtept lat="47.1" lon="8.1"><name>Buoy A</name><desc>red can</desc></rtept>
                <rtept lat="47.2" lon="8.2"><name>WP2</name><desc>20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009</desc></rtept>
                <rtept lat="47.3" lon="8.3"><name>WP3</name></rtept>
              </rte>
            </gpx>
            """;

        var meta = ResourceImporter.ParseGpx(gpx).Routes.Single().PointMeta!;

        await Assert.That(meta[0]).IsEqualTo(new RoutePointMeta("Buoy A", "red can"));
        await Assert.That(meta[1]).IsEqualTo(new RoutePointMeta(null, "20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009"));
        await Assert.That(meta[2]).IsNull();
    }

    [Test]
    [Arguments("[8.2,null]")]
    [Arguments("[\"x\",47.2]")]
    [Arguments("[8.2,true]")]
    [Arguments("[8.2,95]")]
    [Arguments("[8.2]")]
    public async Task ParseGeoJson_WhatIsNotOnTheChart_IsLeftOut_AndSaidSo(string bad)
    {
        static string Feature(string props, string type, string coordinates) =>
            $$$"""{"type":"Feature","properties":{{{{props}}}},"geometry":{"type":"{{{type}}}","coordinates":{{{coordinates}}}}}""";
        var json = $"""
            [ {Feature("\"name\":\"R\"", "LineString", $"[[8.1,47.1],{bad},[8.3,47.3]]")},
              {Feature("\"name\":\"W\"", "Point", bad)},
              {Feature("\"title\":\"N\"", "Point", bad)},
              {Feature("\"name\":\"A\"", "Polygon", $"[[[8.1,47.1],{bad},[8.3,47.3],[8.1,47.1]]]")} ]
            """;

        var result = ResourceImporter.ParseGeoJson(json);

        await Assert.That(result.TotalCount).IsEqualTo(0);
        await Assert.That(string.Join("\n", result.Unusable.Select(u => $"{u.Item}: {u.Reason}"))).IsEqualTo("""
            route 'R': a waypoint of it is missing its position or not on the chart
            waypoint 'W': its position is missing or not on the chart
            note 'N': its position is missing or not on the chart
            region 'A': its outline is not one the chart can show
            """);
    }

    [Test]
    public async Task ParseGeoJson_WhatIsNoRouteOrPin_IsLeftOut_AndSaidSo()
    {
        var result = ResourceImporter.ParseGeoJson("""
            { "type": "FeatureCollection", "features": [
                { "type": "Feature", "properties": { "name": "Tracks" }, "geometry": { "type": "MultiLineString", "coordinates": [] } },
                { "type": "Feature", "properties": { "title": "Idea" }, "geometry": null },
                5 ] }
            """);

        await Assert.That(string.Join("\n", result.Unusable.Select(u => $"{u.Item}: {u.Reason}"))).IsEqualTo("""
            'Tracks': a MultiLineString cannot be imported
            'Idea': it has no place on the chart
            'unnamed': it has no place on the chart
            """);
    }

    [Test]
    public async Task ParseGeoJson_CoordinatesMeta_UnsafeNameBecomesDescription()
    {
        // A raw Signal K dump of a route another client stored with
        // PredictWind's names: the full text survives as description
        // instead of being cut to a 16-character waypoint id.
        var r = ResourceImporter.ParseGeoJson(LineStringWithMeta(
            "[[8.1,47.1],[8.2,47.2],[8.3,47.3]]",
            """[{"name":"20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009"},{"name":"Buoy, A","description":"red can"},{"name":" Harbour ","description":" quay 3 "}]""")).Routes.Single();

        await Assert.That(r.PointMeta![0]).IsEqualTo(new RoutePointMeta(null,
            "2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa"));
        await Assert.That(r.PointMeta[1]).IsEqualTo(new RoutePointMeta(null, "Buoy, A · red can"));
        // Trimmed, then safe: kept as the name.
        await Assert.That(r.PointMeta[2]).IsEqualTo(new RoutePointMeta("Harbour", "quay 3"));
    }

    [Test]
    public async Task ParseGpx_OwnExport_UnsafeNameBecomesDescription()
    {
        const string gpx = """
            <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1" creator="OnaPlotter">
              <rte>
                <rtept lat="47.1" lon="8.1"><name>20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009</name></rtept>
                <rtept lat="47.2" lon="8.2"><name>A name far too long for NMEA</name><desc>note</desc></rtept>
              </rte>
            </gpx>
            """;

        var meta = ResourceImporter.ParseGpx(gpx).Routes.Single().PointMeta!;

        await Assert.That(meta[0]).IsEqualTo(new RoutePointMeta(null,
            "2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa"));
        await Assert.That(meta[1]).IsEqualTo(new RoutePointMeta(null, "A name far too long for NMEA · note"));
    }
}
