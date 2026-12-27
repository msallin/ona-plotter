using System.Globalization;
using System.Text;
using System.Xml;

namespace OnaPlotter.Utilities;

/// <summary>
/// Writes one GPX 1.1 document for <see cref="ResourceExporter"/>, which
/// decides what goes into it; <see cref="GpxFile"/> reads it back. Elements are
/// written in the order of the calls, and GPX 1.1 prescribes one: in a route,
/// track or point <c>name</c> before <c>desc</c>, and both before the points.
/// </summary>
internal sealed class GpxWriter : IDisposable
{
    private const string Gpx = "http://www.topografix.com/GPX/1/1";

    /// <summary>Garmin TrackPointExtension v2, the de-facto standard for speed,
    /// course and depth per track point: OpenCPN, SeaPilot, Navionics, B&amp;G
    /// H-series chartplotters and Garmin devices read it without
    /// configuration.</summary>
    private const string TrackPointExtension = "http://www.garmin.com/xmlschemas/TrackPointExtension/v2";

    // 6 decimals = ~11 cm at the equator. More than enough for a helm passing
    // a passage to a friend; fewer would lose the anchor circle's centre when
    // round-tripped.
    private const string LatLonFormat = "F6";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // The platform's newline would make the file differ by where it is exported.
    private static readonly XmlWriterSettings Settings = new()
    {
        Indent = true, NewLineChars = "\n", OmitXmlDeclaration = true,
    };

    private readonly StringBuilder _text = new();
    private readonly XmlWriter _xml;

    /// <summary>Starts the document and its <c>gpx</c> element.</summary>
    /// <param name="creator">The <c>creator</c> attribute.</param>
    /// <param name="withTrackPointExtension">Whether
    /// <see cref="StartExtension"/> is going to be used. Only then is the
    /// namespace declared: a bare export does not carry an unused one.</param>
    public GpxWriter(string creator, bool withTrackPointExtension = false)
    {
        _xml = XmlWriter.Create(_text, Settings);
        Start("gpx");
        _xml.WriteAttributeString("version", "1.1");
        _xml.WriteAttributeString("creator", creator);
        _xml.WriteAttributeString("xmlns", "xsi", null, "http://www.w3.org/2001/XMLSchema-instance");
        if (withTrackPointExtension) _xml.WriteAttributeString("xmlns", "gpxtpx", null, TrackPointExtension);
    }

    public void Start(string element) => _xml.WriteStartElement(element, Gpx);

    /// <summary>Starts a <c>wpt</c>, <c>rtept</c> or <c>trkpt</c>. GPX has
    /// longitudes within 180 degrees only.</summary>
    public void StartPoint(string element, double lat, double lon)
    {
        Start(element);
        _xml.WriteAttributeString("lat", lat.ToString(LatLonFormat, Inv));
        _xml.WriteAttributeString("lon", ChartPosition.WithinHalfTurn(lon).ToString(LatLonFormat, Inv));
    }

    /// <summary>Closes the element last started.</summary>
    public void End() => _xml.WriteEndElement();

    /// <summary>A text element (<c>name</c>, <c>desc</c>, <c>time</c>), left out
    /// when there is nothing to put in it.</summary>
    public void Text(string element, string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        string clean = XmlText(text);
        if (clean.Length > 0) _xml.WriteElementString(element, Gpx, clean);
    }

    /// <summary>Starts a point's <c>extensions</c> and the
    /// <see cref="TrackPointExtension"/> in it; two <see cref="End"/> close
    /// them.</summary>
    public void StartExtension()
    {
        Start("extensions");
        _xml.WriteStartElement("TrackPointExtension", TrackPointExtension);
    }

    /// <summary>A number in the TrackPointExtension, left out when there is
    /// none.</summary>
    public void ExtensionField(string element, double? value, string format)
    {
        if (value is { } number)
            _xml.WriteElementString(element, TrackPointExtension, number.ToString(format, Inv));
    }

    /// <summary>Closes what is still open and returns the document.</summary>
    public string Finish()
    {
        _xml.Close();
        return _text.ToString();
    }

    public void Dispose() => _xml.Dispose();

    /// <summary><paramref name="text"/> without the characters XML 1.0 cannot
    /// carry (control characters other than tab / CR / LF, lone surrogates):
    /// the writer would throw on them, and text from a peer client or an
    /// imported file can contain them. The same instance when nothing is
    /// dropped.
    /// <code>
    /// "bad \u0001 char" -> "bad  char"
    /// </code>
    /// </summary>
    internal static string XmlText(string text)
    {
        StringBuilder? sb = null;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int length = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2
                : XmlConvert.IsXmlChar(c) ? 1 : 0;
            if (length == 0)
            {
                sb ??= new StringBuilder(text, 0, i, text.Length);
                continue;
            }
            sb?.Append(text, i, length);
            i += length - 1;
        }
        return sb?.ToString() ?? text;
    }
}
