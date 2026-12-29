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

    [Test]
    public async Task NumericCustomName_RoundTripsInBothFormats()
    {
        // A stored name "003" is not generic, so it is the point's name
        // (RoutePointNames.Resolve keeps it); a re-import must not turn
        // it into WP1 on the next save.
        RoutePointMeta?[] meta = [new("003", null), new("WP2", "b")];
        var stored = Store("Numbered", Coords(2), meta);

        var viaGpx = ResourceImporter.ParseGpx(ResourceExporter.RouteGpx(stored)!).Routes.Single();
        var viaGeoJson = ResourceImporter.ParseGeoJson(ResourceExporter.RouteGeoJson(stored)!).Routes.Single();

        await Assert.That(Text(viaGpx.PointMeta)).IsEqualTo("003/∅ | ∅/b");
        await Assert.That(Text(viaGeoJson.PointMeta)).IsEqualTo("003/∅ | ∅/b");
        await Assert.That(RoutePointNames.Resolve(viaGpx.PointMeta, 2)[0]).IsEqualTo("003");
        await Assert.That(RoutePointNames.Resolve(viaGeoJson.PointMeta, 2)[0]).IsEqualTo("003");
    }

    // ---------------- routes OnaPlotter saved export as before -------

    [Test]
    public async Task Gpx_RouteSavedByOnaPlotter_ExportsBarePositionsAsBefore()
    {
        // Every route RouteApi saves carries coordinatesMeta WP1..WPn. Its
        // GPX export must be the bare-position file it always was.
        var stored = Store("Plain", [[47.4, 8.5], [47.5, 8.6]], null, "Two legs");

        var gpx = ResourceExporter.RouteGpx(stored);

        await Assert.That(stored.Feature!.Properties!.PointMeta!.Length).IsEqualTo(2);
        await Assert.That(gpx).IsEqualTo("""
            <gpx version="1.1" creator="OnaPlotter" xmlns="http://www.topografix.com/GPX/1/1">
              <rte>
                <name>Plain</name>
                <desc>Two legs</desc>
                <rtept lat="47.400000" lon="8.500000" />
                <rtept lat="47.500000" lon="8.600000" />
              </rte>
            </gpx>
            """.ReplaceLineEndings("\n"));
        await Assert.That(gpx).IsEqualTo(ResourceExporter.RouteGpx(WithoutMeta(stored)));
    }

    [Test]
    public async Task GeoJson_RouteSavedByOnaPlotter_ExportsAsBefore()
    {
        var stored = Store("Plain", [[47.4, 8.5], [47.5, 8.6]], null, "Two legs");

        var json = ResourceExporter.RouteGeoJson(stored)!;

        await Assert.That(json).IsEqualTo(ResourceExporter.RouteGeoJson(WithoutMeta(stored)));
        using var doc = JsonDocument.Parse(json);
        await Assert.That(doc.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray())
            .IsEquivalentTo(new[] { "name", "description", "distance" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task HrefOnlyMeta_ExportsAsBefore()
    {
        // A peer route whose coordinatesMeta points at waypoint resources.
        var stored = Store("Peer", [[47.4, 8.5], [47.5, 8.6]], null);
        stored.Feature!.Properties!.CoordinatesMeta = JsonDocument.Parse(
            """[{"href":"/resources/waypoints/a"},{"href":"/resources/waypoints/b"}]""").RootElement.Clone();

        await Assert.That(ResourceExporter.RouteGpx(stored)).IsEqualTo(ResourceExporter.RouteGpx(WithoutMeta(stored)));
        await Assert.That(ResourceExporter.RouteGeoJson(stored)).IsEqualTo(ResourceExporter.RouteGeoJson(WithoutMeta(stored)));
    }

    // ---------------- normalisation ----------------------------------

    [Test]
    public async Task PaddedDescription_RoundTripsTrimmed_InBothFormats()
    {
        RoutePointMeta?[] meta = [new(null, "  padded  "), null];
        var stored = Store("Pad", Coords(2), meta);

        var viaGpx = ResourceImporter.ParseGpx(ResourceExporter.RouteGpx(stored)!).Routes.Single();
        var viaGeoJson = ResourceImporter.ParseGeoJson(ResourceExporter.RouteGeoJson(stored)!).Routes.Single();

        await Assert.That(Text(viaGpx.PointMeta)).IsEqualTo("∅/padded | -");
        await Assert.That(Text(viaGeoJson.PointMeta)).IsEqualTo("∅/padded | -");
    }

    [Test]
    public async Task GeoJson_NoteWithoutATitle_ComesBackAsANote()
    {
        var note = new SignalkNote { Id = "n1", Position = new NotePosition { Latitude = 47.4, Longitude = 8.5 } };

        var back = ResourceImporter.ParseGeoJson(ResourceExporter.NoteGeoJson(note)!);

        await Assert.That(back.Notes.Single().Title).IsEqualTo("Imported note");
        await Assert.That(back.Waypoints).IsEmpty();
    }

    [Test]
    public async Task GeoJson_Waypoint_DescriptionRoundTrips()
    {
        var w = new SignalkWaypoint { Name = "Anchorage", Description = "Sand, 6 m", Latitude = 47.25, Longitude = 8.75 };

        var back = ResourceImporter.ParseGeoJson(ResourceExporter.WaypointGeoJson(w, new ShareStamp(new(null, null, null), DateTimeOffset.UnixEpoch))!).Waypoints.Single();

        await Assert.That(back.Name).IsEqualTo("Anchorage");
        await Assert.That(back.Description).IsEqualTo("Sand, 6 m");
    }

    // ---------------- helpers --------------------------------------

    /// <summary>The route as the server returns it after RouteApi.SaveAsync:
    /// the POST body RouteFeatureBody builds, read back as SignalkRoute.</summary>
    private static SignalkRoute Store(string name, double[][] coordsLatLon, RoutePointMeta?[]? meta,
        string? description = null)
    {
        var body = GeoJsonBuilder.RouteFeatureBody(
            name, GeoJsonBuilder.LineString(coordsLatLon), coordsLatLon.Length, 1000, description, meta);
        return JsonSerializer.Deserialize<SignalkRoute>(JsonSerializer.Serialize(body))!;
    }

    /// <summary>The same route without coordinatesMeta: what every route
    /// exported as before point meta was exported.</summary>
    private static SignalkRoute WithoutMeta(SignalkRoute route)
    {
        var copy = JsonSerializer.Deserialize<SignalkRoute>(JsonSerializer.Serialize(route))!;
        copy.Feature!.Properties!.CoordinatesMeta = null;
        return copy;
    }

    // Order-sensitive text forms: point i must keep point i's data.
    private static string Flat(double[][] coords) =>
        string.Join(";", coords.Select(p => string.Join(",", p.Select(v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))));

    private static string Text(IEnumerable<RoutePointMeta?>? meta) =>
        meta is null ? "<null>" : string.Join(" | ", meta.Select(m => m is null ? "-" : $"{m.Name ?? "∅"}/{m.Description ?? "∅"}"));

    private static double[][] Coords(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new[] { 47.0 + i * 0.1, 8.0 + i * 0.1 })];
}
