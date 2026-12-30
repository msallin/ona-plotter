using System.Text;
using System.Xml;

namespace OnaPlotter.Utilities;

/// <summary>
/// What <see cref="ResourceImporter"/> uses of a GPX file: its creator, routes,
/// tracks and waypoints, each in the order it stands there. Read in one pass,
/// forward only, so no tree of the whole file is built beside its text.
/// <code>
/// &lt;gpx creator="x"&gt;&lt;rte&gt;&lt;name&gt; Home &lt;/name&gt;&lt;rtept lat="47,5" lon="8.5"/&gt;&lt;/rte&gt;&lt;/gpx&gt;
///   -> Creator "x", Routes [ "Home": [47.5, 8.5] ]
/// </code>
/// <para>
/// Lenient about the structure: routes, tracks and waypoints are found at any
/// depth, and the children of each in any order. A route point counts only
/// directly in its route, a track point only in a segment of its track, a name
/// and a description only directly in what they belong to. Of several names the
/// first counts, also a blank one. Elements within the name or description of a
/// route, track or point are only text: that of the first is read, a further
/// one is passed over whole.
/// </para>
/// <para>
/// The namespace is the root element's: GPX 1.0 (GPSBabel defaults, older
/// loggers) uses <c>.../GPX/1/0</c>, and some hand-written files declare none.
/// The element names read here are the same in 1.0 and 1.1. The root element
/// itself is never a route, track or waypoint.
/// </para>
/// </summary>
internal sealed class GpxFile
{
    // Entities the file declares itself are read, up to 10 million characters
    // in all. Nothing outside the file is: there is no resolver.
    private static readonly XmlReaderSettings Settings = new()
    {
        IgnoreWhitespace = true,
        DtdProcessing = DtdProcessing.Parse,
        MaxCharactersFromEntities = 10_000_000,
        XmlResolver = null,
    };

    /// <summary>The root element's <c>creator</c> attribute.</summary>
    public string? Creator { get; private init; }
    public List<GpxLine> Routes { get; } = [];
    public List<GpxLine> Tracks { get; } = [];
    public List<GpxPoint> Waypoints { get; } = [];

    /// <summary>An element whose children are read, and which may still be open
    /// where the reader is. <paramref name="Line"/> takes its points,
    /// <paramref name="Item"/> its name and description.</summary>
    private readonly record struct OpenElement(int Depth, string Name, GpxLine? Line, GpxItem? Item);

    /// <exception cref="XmlException">The file is not well-formed.</exception>
    public static GpxFile Parse(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), Settings);
        // Throws for a file without a root element.
        reader.MoveToContent();
        string gpx = reader.NamespaceURI;
        var file = new GpxFile { Creator = reader.GetAttribute("creator") };

        // A stack and no recursion: a hostile file may nest deeper than the
        // call stack goes. What it holds is in the order of the depths, so an
        // element's parent, if read at all, is the top one, one level up.
        var open = new Stack<OpenElement>();
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            // Ended elements go at every start tag, also one of another
            // namespace: its children are not those of the element before it.
            while (open.TryPeek(out var ended) && ended.Depth >= reader.Depth) open.Pop();
            if (reader.NamespaceURI != gpx) continue;
            var parent = open.TryPeek(out var top) && top.Depth == reader.Depth - 1 ? top : default;
            file.ReadElement(reader, parent, open);
        }
        return file;
    }

    // parent is default when the element above is not one of those read.
    private void ReadElement(XmlReader reader, OpenElement parent, Stack<OpenElement> open)
    {
        switch (reader.LocalName)
        {
            case "rte": OpenLine(Routes); break;
            case "trk": OpenLine(Tracks); break;
            // A segment has no name of its own; its points are the track's.
            case "trkseg" when parent.Name == "trk": Open(parent.Line, null); break;
            case "wpt": OpenPoint(Waypoints); break;
            case "rtept" when parent.Name == "rte":
            case "trkpt" when parent.Name == "trkseg": OpenPoint(parent.Line!.Points); break;
            case "name" when parent.Item is { WantsName: true } item: item.TakeName(ReadText(reader)); break;
            case "desc" when parent.Item is { WantsDescription: true } item: item.TakeDescription(ReadText(reader)); break;
            // A further one is passed over, with all that is in it. Not with
            // Skip(), which lands behind it: the loop would miss what is there.
            case "name" or "desc" when parent.Item is not null: ReadText(reader); break;
        }

        void Open(GpxLine? line, GpxItem? item) =>
            open.Push(new(reader.Depth, reader.LocalName, line, item));

        void OpenLine(List<GpxLine> lines)
        {
            var line = new GpxLine();
            lines.Add(line);
            Open(line, line);
        }

        void OpenPoint(List<GpxPoint> points)
        {
            var point = new GpxPoint(ReadPosition(reader));
            points.Add(point);
            Open(null, point);
        }
    }

    // lat and lon are attributes without a prefix.
    private static double[]? ReadPosition(XmlReader reader) =>
        ResourceImporter.TryParseGpxCoordinate(reader.GetAttribute("lat"), 90, out double lat)
        && ResourceImporter.TryParseGpxCoordinate(reader.GetAttribute("lon"), 180, out double lon)
            ? [lat, lon]
            : null;

    /// <summary>The text of the element the reader is on, with that of the
    /// elements in it, CDATA included, comments not. Leaves the reader at its
    /// end.
    /// <code>
    /// &lt;name&gt;a &lt;b&gt;c&lt;/b&gt;&lt;!--x--&gt; &lt;![CDATA[&lt;d&gt;]]&gt;&lt;/name&gt; -> "a c &lt;d&gt;"
    /// </code>
    /// </summary>
    private static string ReadText(XmlReader reader)
    {
        if (reader.IsEmptyElement) return "";
        int depth = reader.Depth;
        string text = "";
        // Only for text in several pieces: almost every name is one.
        StringBuilder? pieces = null;
        // An element that does not end makes Read throw.
        for (reader.Read(); reader.Depth > depth; reader.Read())
        {
            if (reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace))
                continue;
            if (text.Length == 0) text = reader.Value;
            else (pieces ??= new StringBuilder(text)).Append(reader.Value);
        }
        return pieces?.ToString() ?? text;
    }
}

/// <summary>What has a name and a description. Both are trimmed, and blank
/// reads as missing: a rename prompt is not pre-filled with an empty text that
/// the helm would skip on Enter.</summary>
internal abstract class GpxItem
{
    // Null: none read. Empty: read, but blank.
    private string? _name, _description;

    public string? Name => _name is "" ? null : _name;
    public string? Description => _description is "" ? null : _description;

    /// <summary>Whether no name has been read yet; a blank one counts.</summary>
    public bool WantsName => _name is null;
    public bool WantsDescription => _description is null;

    public void TakeName(string text) => _name = text.Trim();
    public void TakeDescription(string text) => _description = text.Trim();
}

/// <summary>A route, or a track with its segments joined.</summary>
internal sealed class GpxLine : GpxItem
{
    public List<GpxPoint> Points { get; } = [];
}

/// <summary>A route point, track point or waypoint.</summary>
/// <param name="latLon">Null when the position is missing or not on the chart.</param>
internal sealed class GpxPoint(double[]? latLon) : GpxItem
{
    /// <summary><c>[lat, lon]</c>.</summary>
    public double[]? LatLon { get; } = latLon;
}
