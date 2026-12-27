using System.Text;
using System.Xml;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The GPX the export writes, to the byte, and what the import takes from files
/// that are unusual but well-formed: other plotters read the one, and write the
/// other.
/// </summary>
public class GpxContractTests
{
    private const string TwoPoints = "<rtept lat='1' lon='2'/><rtept lat='3' lon='4'/>";
    private static readonly DateTime T0 = new(2026, 4, 30, 12, 0, 0, DateTimeKind.Utc);

    // ---------------- Export ---------------------------------------

    [Test]
    public async Task ATripWithAllFields_IsWrittenExactlySo()
    {
        TrackPoint[] points =
        [
            new(T0, 47.4, 8.5, 5.0, Math.PI, null, null, null, null, 12.0),
            new(T0.AddSeconds(1.5), 47.5, 8.6, null, null, null, null, null, null, null),
        ];

        var gpx = ResourceExporter.TripGpx("Trip", points, new(Speed: true, Course: true, Depth: true));

        await Assert.That(gpx).IsEqualTo("""
            <gpx version="1.1" creator="OnaPlotter" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:gpxtpx="http://www.garmin.com/xmlschemas/TrackPointExtension/v2" xmlns="http://www.topografix.com/GPX/1/1">
              <trk>
                <name>Trip</name>
                <trkseg>
                  <trkpt lat="47.400000" lon="8.500000">
                    <time>2026-04-30T12:00:00.0000000Z</time>
                    <extensions>
                      <gpxtpx:TrackPointExtension>
                        <gpxtpx:speed>5.00</gpxtpx:speed>
                        <gpxtpx:course>180.0</gpxtpx:course>
                        <gpxtpx:depth>12.00</gpxtpx:depth>
                      </gpxtpx:TrackPointExtension>
                    </extensions>
                  </trkpt>
                  <trkpt lat="47.500000" lon="8.600000">
                    <time>2026-04-30T12:00:01.5000000Z</time>
                  </trkpt>
                </trkseg>
              </trk>
            </gpx>
            """.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task TextIsEscaped_AndLinesEndInLf()
    {
        var pin = new SignalkWaypoint
        {
            Name = "A & <B> \"C\" 'D' ]]> é 😀", Description = "one\r\ntwo\rthree\nfour\tfive", Latitude = 1, Longitude = 2,
        };

        await Assert.That(ResourceExporter.WaypointGpx(pin)).IsEqualTo("""
            <gpx version="1.1" creator="OnaPlotter" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns="http://www.topografix.com/GPX/1/1">
              <wpt lat="1.000000" lon="2.000000">
                <name>A &amp; &lt;B&gt; "C" 'D' ]]&gt; é 😀</name>
                <desc>one
            two
            three
            four	five</desc>
              </wpt>
            </gpx>
            """.ReplaceLineEndings("\n"));
    }

    [Test]
    [Arguments(true, false, false, "speed")]
    [Arguments(false, true, false, "course")]
    [Arguments(false, false, true, "depth")]
    public async Task ATripFieldNotAskedFor_IsNotWritten(bool speed, bool course, bool depth, string asked)
    {
        TrackPoint[] points =
        [
            new(T0, 47.4, 8.5, 5.0, Math.PI, null, null, null, null, 12.0),
            new(T0.AddSeconds(1), 47.5, 8.6, 5.0, Math.PI, null, null, null, null, 12.0),
        ];

        var gpx = ResourceExporter.TripGpx("Trip", points, new(speed, course, depth))!;

        foreach (var field in new[] { "speed", "course", "depth" })
            await Assert.That(gpx.Contains($"<gpxtpx:{field}>")).IsEqualTo(field == asked).Because(field);
    }

    // ---------------- Import ---------------------------------------

    [Test]
    [Arguments("<name>late</name>", "late")]
    [Arguments("<name> a <b>c</b><!--x--> d<?p x?><![CDATA[<e>]]>&amp;&#65;</name>", "a c d<e>&A")]
    [Arguments("<name>a<b> </b>c</name>", "ac")]
    [Arguments("<name xml:space='preserve'>a<b> </b>c</name>", "a c")]
    [Arguments("<name>first</name><name>second</name>", "first")]
    [Arguments("<name/><name>second</name>", "Imported route")]
    [Arguments("<extensions><name>not its own</name></extensions>", "Imported route")]
    [Arguments("<x xmlns='other'><name xmlns=''>not its own</name></x>", "Imported route")]
    public async Task ParseGpx_NameOfARoute(string xml, string expected)
    {
        var route = ResourceImporter.ParseGpx($"<gpx><rte>{TwoPoints}{xml}</rte></gpx>").Routes.Single();

        await Assert.That(route.Name).IsEqualTo(expected);
    }

    [Test]
    [Arguments("")]
    // A further name is not read at all.
    [Arguments("<name/><name><wpt lat='1' lon='2'/></name><desc/><desc><wpt lat='1' lon='2'/></desc>")]
    public async Task ParseGpx_WhatStandsInAName_IsOnlyItsText(string further)
    {
        var result = ResourceImporter.ParseGpx(
            $"<gpx><rte><name>a<wpt lat='1' lon='2'/><rte/><trk/>b</name>{further}{TwoPoints}</rte></gpx>");

        var route = result.Routes.Single();
        await Assert.That(route.Name).IsEqualTo("ab");
        await Assert.That(route.CoordsLatLon.Length).IsEqualTo(2);
        await Assert.That(result.Waypoints.Count + result.Unusable.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ParseGpx_OnlyTheRootsNamespaceCounts()
    {
        var result = ResourceImporter.ParseGpx("""
            <g:gpx xmlns:g="http://www.topografix.com/GPX/1/1" xmlns:o="other">
              <g:wpt lat="1" lon="2" o:lat="9"><name>none</name><g:name>g</g:name></g:wpt>
              <o:wpt lat="3" lon="4" /><wpt lat="5" lon="6" /><g:wpt o:lat="7" lon="8" />
            </g:gpx>
            """);

        await Assert.That(result.Waypoints.Single()).IsEqualTo(new ImportedWaypoint("g", null, 1, 2));
        await Assert.That(result.Unusable.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ParseGpx_AnElementAfterAPoint_IsNotOfThatPoint()
    {
        var result = ResourceImporter.ParseGpx(
            "<gpx><wpt lat='1' lon='2'/><x xmlns='other'><name xmlns=''>stray</name></x></gpx>");

        await Assert.That(result.Waypoints.Single().Name).IsEqualTo("Imported waypoint");
    }

    [Test]
    public async Task ParseGpx_WhatStandsDeeper_IsFound_InTheOrderOfTheFile()
    {
        var result = ResourceImporter.ParseGpx($"""
            <gpx><rte>{TwoPoints}<extensions>
              <rte><name>inner</name>{TwoPoints}</rte><wpt lat="1" lon="2"><name>pin</name></wpt>
            </extensions><name>outer</name></rte></gpx>
            """);

        await Assert.That(string.Join(" ", result.Routes.Select(r => r.Name))).IsEqualTo("outer inner");
        await Assert.That(result.Waypoints.Single().Name).IsEqualTo("pin");
    }

    [Test]
    [Arguments("rte")]
    [Arguments("trk")]
    [Arguments("wpt")]
    public async Task ParseGpx_TheRootItselfIsNothing(string root)
    {
        var result = ResourceImporter.ParseGpx($"<{root} lat='1' lon='2'>{TwoPoints}</{root}>");

        await Assert.That(result.TotalCount + result.Unusable.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ParseGpx_ATrackHasThePointsOfItsSegmentsOnly()
    {
        var route = ResourceImporter.ParseGpx("""
            <gpx><trk><trkpt lat="80" lon="80" />
              <trkseg><name>segment</name><trkpt lat="1" lon="2" /></trkseg><trkseg><trkpt lat="3" lon="4" /></trkseg>
            </trk></gpx>
            """).Routes.Single();

        await Assert.That(route.Name).IsEqualTo("Imported track");
        await Assert.That(string.Join(";", route.CoordsLatLon.Select(c => $"{c[0]},{c[1]}"))).IsEqualTo("1,2;3,4");
    }

    [Test]
    public async Task ParseGpx_ReadsTheFilesOwnEntities_AndNothingOutsideIt()
    {
        var secret = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(secret, "secret");
            var route = ResourceImporter.ParseGpx($"""
                <!DOCTYPE gpx SYSTEM "http://127.0.0.1:1/gpx.dtd" [
                  <!ENTITY own "Home"><!ENTITY other SYSTEM "{new Uri(secret)}">
                ]>
                <gpx><rte><name>&own;[&other;]</name>{TwoPoints}</rte></gpx>
                """).Routes.Single();

            await Assert.That(route.Name).IsEqualTo("Home[]");
        }
        finally { File.Delete(secret); }
    }

    [Test]
    [Arguments("<not valid xml")]
    [Arguments("<gpx><rte></gpx>")]
    [Arguments("<gpx><wpt lat='1' lon='2'/>")]
    [Arguments("<gpx/><gpx/>")]
    [Arguments("<gpx/>text")]
    [Arguments(" <?xml version='1.0'?><gpx/>")]
    [Arguments("<gpx><o:wpt/></gpx>")]
    [Arguments("<gpx><wpt lat='1' lat='2'/></gpx>")]
    [Arguments("<gpx><name>&none;</name></gpx>")]
    [Arguments("<gpx><name>\u0001</name></gpx>")]
    [Arguments("<!-- no root -->")]
    [Arguments("<!DOCTYPE gpx [<!ENTITY a '&a;'>]><gpx>&a;</gpx>")]
    public async Task ParseGpx_NotWellFormed_Throws(string xml) =>
        await Assert.That(() => ResourceImporter.ParseGpx(xml)).Throws<XmlException>();

    [Test]
    public async Task ParseGpx_EntitiesThatMultiply_AreStopped()
    {
        var bomb = new StringBuilder("<!DOCTYPE gpx [<!ENTITY a0 'aaaaaaaaaa'>");
        for (int i = 1; i < 10; i++)
            bomb.Append($"<!ENTITY a{i} '").Insert(bomb.Length, $"&a{i - 1};", 10).Append("'>");
        bomb.Append("]><gpx><wpt lat='1' lon='2'><name>&a9;</name></wpt></gpx>");

        await Assert.That(() => ResourceImporter.ParseGpx(bomb.ToString())).Throws<XmlException>();
    }
}
