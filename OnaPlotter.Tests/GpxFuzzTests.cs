using System.Text;
using System.Xml;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>A damaged GPX file is read or refused as not well-formed, and what
/// is exported under any name is imported under it again.</summary>
public class GpxFuzzTests
{
    private static readonly int s_seeds =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int n) ? n : 300;

    private const string Valid = """
        <?xml version="1.0"?>
        <!DOCTYPE gpx [<!ENTITY n "Home &amp; dry">]>
        <gpx xmlns="http://www.topografix.com/GPX/1/1" xmlns:o="other" creator="OnaPlotter">
          <wpt lat="47,5" lon="8.5"><name>&n;</name><desc><![CDATA[<d>]]></desc></wpt>
          <rte><name xml:space="preserve">a<b> </b>c</name><rtept lat="1" lon="2"/><rtept lat="3" lon="4"><o:x/></rtept></rte>
          <trk><!--t--><trkseg><trkpt lat="1" lon="2"><time>2026-01-01T00:00:00Z</time></trkpt><trkpt lat="x" lon="4"/></trkseg></trk>
        </gpx>
        """;

    [Test]
    public async Task ADamagedFile_IsReadOrRefusedAsNotWellFormed()
    {
        // Damage counts only in a file that reads without it.
        await Assert.That(ResourceImporter.ParseGpx(Valid).Waypoints.Single().Name).IsEqualTo("Home & dry");

        const string inserted = "<>&;'\"/!-[]?=: \0\uFFFE\uD800axé";
        for (int seed = 0; seed < s_seeds * 10; seed++)
        {
            var random = new Random(seed);
            var text = new StringBuilder(Valid);
            for (int damage = random.Next(1, 5); damage > 0 && text.Length > 0; damage--)
            {
                int at = random.Next(text.Length);
                switch (random.Next(4))
                {
                    case 0: text.Remove(at, Math.Min(random.Next(1, 20), text.Length - at)); break;
                    case 1: text.Insert(at, inserted[random.Next(inserted.Length)]); break;
                    case 2: text.Length = at; break;
                    default:
                        int from = random.Next(text.Length);
                        text.Insert(at, text.ToString(from, Math.Min(random.Next(1, 60), text.Length - from)));
                        break;
                }
            }

            Exception? thrown = null;
            try { ResourceImporter.ParseGpx(text.ToString()); }
            catch (Exception e) { thrown = e; }

            await Assert.That(thrown is null or XmlException).IsTrue().Because($"seed {seed}: {thrown}");
        }
    }

    [Test]
    public async Task ANameAndADescription_SurviveExportAndImport()
    {
        // Markup, line ends, whitespace, characters XML lacks and halves of
        // surrogate pairs.
        string[] pieces = ["a", "Z", " ", "<", ">", "&", "\"", "'", "]]>", "&amp;", "\r", "\n", "\t",
            "é", "\u00A0", "\u2028", "😀", "\u0000", "\u0001", "\uD800", "\uDC00", "\uFFFF"];
        for (int seed = 0; seed < s_seeds; seed++)
        {
            var random = new Random(seed);
            string Text() => string.Concat(Enumerable.Range(0, random.Next(10)).Select(_ => pieces[random.Next(pieces.Length)]));
            var pin = new SignalkWaypoint { Name = Text(), Description = Text(), Latitude = 1, Longitude = 2 };

            var read = ResourceImporter.ParseGpx(ResourceExporter.WaypointGpx(pin)!).Waypoints.Single();

            await Assert.That(read.Name).IsEqualTo(Read(pin.Name) ?? "Imported waypoint").Because($"seed {seed}");
            await Assert.That(read.Description).IsEqualTo(Read(pin.Description)).Because($"seed {seed}");
        }

        // What the file gives back: without what XML lacks, with LF line ends,
        // trimmed, blank as none.
        static string? Read(string text)
        {
            string read = GpxWriter.XmlText(text).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            return read.Length == 0 ? null : read;
        }
    }
}
