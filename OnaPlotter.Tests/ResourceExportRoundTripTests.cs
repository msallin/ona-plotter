using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Export -> import round trips: a route OnaPlotter stored (built through
/// the same <see cref="GeoJsonBuilder.RouteFeatureBody"/> the RouteApi
/// POSTs, then read back the way the server returns it), exported as GPX
/// or GeoJSON and imported again, keeps its geometry, point descriptions
/// and custom point names. The PredictWind case is the real-world one: a
/// forecast route imported from PredictWind, shared with a crew member
/// as a file, imported on their plotter.
/// </summary>
public class ResourceExportRoundTripTests
{
    // ---------------- GPX ------------------------------------------

    [Test]
    public async Task Gpx_PredictWindRoute_RoundTripsToTheSamePointMeta()
    {
        // Use case: PredictWind import -> save -> export GPX -> re-import.
        var first = ResourceImporter.ParseGpx(ResourceImporterTests.PredictWindGpx(",")).Routes.Single();
        var stored = Store(first.Name, first.CoordsLatLon, first.PointMeta);

        var gpx = ResourceExporter.RouteGpx(stored)!;
        var second = ResourceImporter.ParseGpx(gpx).Routes.Single();

        await Assert.That(Flat(second.CoordsLatLon)).IsEqualTo(Flat(first.CoordsLatLon));
        await Assert.That(Text(second.PointMeta)).IsEqualTo(Text(first.PointMeta));
        // The decoded description is carried verbatim, not decoded again.
        await Assert.That(second.PointMeta![0]!.Description)
            .IsEqualTo("2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa");
    }

    [Test]
    public async Task Gpx_CustomNamesAndGaps_RoundTripExactly()
    {
        // Use case: a route with a peer client's custom point names and
        // descriptions on some points only.
        RoutePointMeta?[] meta =
        [
            new("Buoy A", "red can"),
            null,
            new(null, "Reef, keep 0.5 nm off"),
            new("Harbour", null),
        ];
        var stored = Store("Round trip", Coords(4), meta);

        var gpx = ResourceExporter.RouteGpx(stored)!;
        var back = ResourceImporter.ParseGpx(gpx).Routes.Single();

        await Assert.That(Text(back.PointMeta)).IsEqualTo(Text(meta));
        await Assert.That(RoutePointNames.Resolve(back.PointMeta, 4))
            .IsEquivalentTo(new[] { "Buoy A", "WP2", "WP3", "Harbour" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Gpx_RouteWithoutPointMeta_ReimportsWithoutPointMeta()
    {
        // A hand-drawn route: every rtept is named WP1..WPn, which the
        // import reads as plain numbering, so the re-import POSTs the same
        // body as the original route.
        var stored = Store("Plain", Coords(3), null);

        var back = ResourceImporter.ParseGpx(ResourceExporter.RouteGpx(stored)!).Routes.Single();

        await Assert.That(back.PointMeta).IsNull();
    }

    [Test]
    public async Task Gpx_ForeignFileWithSameShape_StillDecodedAsFreeText()
    {
        // The own-export rule hangs on creator="OnaPlotter" only: another
        // tool's file with a custom rtept name keeps today's reading
        // (name -> description).
        const string gpx = """
            <gpx xmlns="http://www.topografix.com/GPX/1/1" version="1.1" creator="OpenCPN">
              <rte>
                <rtept lat="47.1" lon="8.1"><name>Buoy A</name><desc>red can</desc></rtept>
                <rtept lat="47.2" lon="8.2" />
              </rte>
            </gpx>
            """;

        var meta = ResourceImporter.ParseGpx(gpx).Routes.Single().PointMeta!;

        await Assert.That(meta[0]).IsEqualTo(new RoutePointMeta(null, "Buoy A · red can"));
    }

    [Test]
    public async Task Gpx_Waypoint_DescriptionRoundTrips()
    {
        var w = new SignalkWaypoint
        {
            Name = "Anchorage",
            Description = "Sand, 6 m, good holding",
            Latitude = 47.25,
            Longitude = 8.75,
        };

        var back = ResourceImporter.ParseGpx(ResourceExporter.WaypointGpx(w)!).Waypoints.Single();

        await Assert.That(back.Name).IsEqualTo("Anchorage");
        await Assert.That(back.Description).IsEqualTo("Sand, 6 m, good holding");
    }

    // ---------------- GeoJSON --------------------------------------

    [Test]
    public async Task GeoJson_PredictWindRoute_RoundTripsToTheSamePointMeta()
    {
        var first = ResourceImporter.ParseGpx(ResourceImporterTests.PredictWindGpx(",")).Routes.Single();
        var stored = Store(first.Name, first.CoordsLatLon, first.PointMeta);

        var back = ResourceImporter.ParseGeoJson(ResourceExporter.RouteGeoJson(stored)!).Routes.Single();

        await Assert.That(Flat(back.CoordsLatLon)).IsEqualTo(Flat(first.CoordsLatLon));
        await Assert.That(Text(back.PointMeta)).IsEqualTo(Text(first.PointMeta));
    }

    [Test]
    public async Task GeoJson_CustomNamesAndGaps_RoundTripExactly()
    {
        RoutePointMeta?[] meta = [new("Buoy A", "red can"), null, new(null, "Reef")];
        var stored = Store("Round trip", Coords(3), meta);

        var back = ResourceImporter.ParseGeoJson(ResourceExporter.RouteGeoJson(stored)!).Routes.Single();

        await Assert.That(Text(back.PointMeta)).IsEqualTo(Text(meta));
    }

    [Test]
    public async Task GeoJson_RouteWithoutPointMeta_ReimportsWithoutPointMeta()
    {
        var stored = Store("Plain", Coords(3), null);

        var back = ResourceImporter.ParseGeoJson(ResourceExporter.RouteGeoJson(stored)!).Routes.Single();

        await Assert.That(back.PointMeta).IsNull();
    }

    // ---------------- helpers --------------------------------------

    /// <summary>The route as the server returns it after RouteApi.SaveAsync:
    /// the POST body RouteFeatureBody builds, read back as SignalkRoute.</summary>
    private static SignalkRoute Store(string name, double[][] coordsLatLon, RoutePointMeta?[]? meta)
    {
        var lonLat = coordsLatLon.Select(p => new[] { p[1], p[0] }).ToArray();
        var body = GeoJsonBuilder.RouteFeatureBody(
            name, new { type = "LineString", coordinates = lonLat }, lonLat.Length, 1000, null, meta);
        return JsonSerializer.Deserialize<SignalkRoute>(JsonSerializer.Serialize(body))!;
    }

    // Order-sensitive text forms: point i must keep point i's data.
    private static string Flat(double[][] coords) =>
        string.Join(";", coords.Select(p => string.Join(",", p.Select(v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))));

    private static string Text(IEnumerable<RoutePointMeta?>? meta) =>
        meta is null ? "<null>" : string.Join(" | ", meta.Select(m => m is null ? "-" : $"{m.Name ?? "∅"}/{m.Description ?? "∅"}"));

    private static double[][] Coords(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new[] { 47.0 + i * 0.1, 8.0 + i * 0.1 })];
}
