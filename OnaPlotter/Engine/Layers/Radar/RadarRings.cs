using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Radar;

/// <summary>
/// A radar picture's range rings, as <c>radarHost.leaflet.js</c> draws
/// them: <see cref="RingCount"/> rings at even fractions of the picture's
/// range (1/N .. N/N), the outer one (the picture's edge, the active ring)
/// 2 px solid at 0.9, the inner ones 1 px dashed 4 5 at 0.4. Each ring is
/// the shape Leaflet's <c>L.circle</c> projects (<c>_project</c> on the
/// Earth CRS): an ellipse on the Mercator plane between the projected points
/// the radius due north and due south of the centre, centred half way between
/// them, its east-west radius from the longitude span at that middle
/// latitude, <see cref="Segments"/> chords. Written relative to the
/// picture's centre, so a moving anchor moves only the batch origin; the
/// ring tops (where the labels sit) come with them.
/// </summary>
internal sealed class RadarRings
{
    /// <summary>The most rings (radarLayer.js clamps to 1..8).</summary>
    public const int MaxCount = 8;

    /// <summary>Chords per ring: at a 1000 px radius a 128-gon strays 0.3 px.</summary>
    public const int Segments = 128;

    public const float ActiveWidthPx = 2;
    public const double ActiveOpacity = 0.9;
    public const float InnerWidthPx = 1;
    public const float InnerDashPx = 4;
    public const float InnerGapPx = 5;
    public const double InnerOpacity = 0.4;

    /// <summary>The rings are written again once the latitude moves the
    /// outer ring by more than this, in screen px.</summary>
    public const double TolerancePx = 0.25;

    // L.CRS.Earth.R, the radius Leaflet's circles use.
    private const double EarthRadiusMetres = 6_371_000;
    private const double DegToRad = Math.PI / 180;

    private static readonly double[] UnitCos = Unit(Math.Cos);
    private static readonly double[] UnitSin = Unit(Math.Sin);

    private readonly float[] _records = new float[MaxCount * Segments * LineRecord.Floats];
    private readonly double[] _topOffsets = new double[MaxCount];
    private int _length;
    private int _count;
    private double _range;
    private Rgba _color;
    private double _outerRadiusX;
    private double _outerRadiusY;

    /// <summary>The rings written, 0 for none.</summary>
    public int RingCount => _count;

    /// <summary>The records of the rings written.</summary>
    public ReadOnlySpan<float> Records => _records.AsSpan(0, _length);

    /// <summary>Ring <paramref name="ring"/>'s radius in metres (0 is the
    /// innermost) of <paramref name="count"/> rings out to
    /// <paramref name="rangeMetres"/>.</summary>
    public static double RadiusMetres(int ring, int count, double rangeMetres) => (ring + 1) / (double)count * rangeMetres;

    /// <summary>Ring <paramref name="ring"/>'s top (its north point, where
    /// its label sits) in world units from the centre, negative (north is
    /// up).</summary>
    public double TopOffset(int ring) => _topOffsets[ring];

    /// <summary>Forgets the rings: the next <see cref="Update"/> writes them.</summary>
    public void Clear()
    {
        _length = 0;
        _count = 0;
    }

    /// <summary>
    /// Writes <paramref name="count"/> rings out to
    /// <paramref name="rangeMetres"/> about (<paramref name="lat"/>,
    /// <paramref name="lon"/>) when they differ from those written: another
    /// count, range or colour, or a latitude that moves the outer ring by
    /// more than <see cref="TolerancePx"/> at <paramref name="scale"/> px a
    /// world unit. True when it wrote them. With the centre where it was
    /// (<paramref name="moved"/> false) and the same count, range and colour
    /// nothing is computed.
    /// </summary>
    public bool Update(int count, double rangeMetres, double lat, double lon, Rgba color, double scale, bool moved)
    {
        bool same = _length > 0 && count == _count && rangeMetres == _range && color == _color;
        if (same && !moved) return false;
        var (_, outerX, outerY, _) = Ellipse(rangeMetres, lat, lon);
        if (same
            && Math.Abs(outerX - _outerRadiusX) * scale <= TolerancePx && Math.Abs(outerY - _outerRadiusY) * scale <= TolerancePx)
            return false;
        var active = color.WithOpacity(ActiveOpacity);
        var inner = color.WithOpacity(InnerOpacity);
        double anchorY = Projection.ToWorld(lat, lon).Y;
        int n = 0;
        for (int ring = 0; ring < count; ring++)
        {
            bool isActive = ring == count - 1;
            var (top, rx, ry, midY) = Ellipse(RadiusMetres(ring, count, rangeMetres), lat, lon);
            _topOffsets[ring] = top - anchorY;
            double cy = midY - anchorY;
            double along = 0;
            for (int s = 0; s < Segments; s++)
            {
                int e = s + 1 == Segments ? 0 : s + 1;
                double x0 = rx * UnitSin[s], y0 = cy - ry * UnitCos[s];
                double x1 = rx * UnitSin[e], y1 = cy - ry * UnitCos[e];
                LineRecord.Write(_records.AsSpan(n++ * LineRecord.Floats), (float)x0, (float)y0, (float)x1, (float)y1,
                    (float)along, isActive ? ActiveWidthPx : InnerWidthPx,
                    isActive ? 0 : InnerDashPx, isActive ? 0 : InnerGapPx, isActive ? active : inner);
                along += Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
            }
        }
        _length = n * LineRecord.Floats;
        _count = count;
        _range = rangeMetres;
        _color = color;
        _outerRadiusX = outerX;
        _outerRadiusY = outerY;
        return true;
    }

    // L.Circle._project on the Earth CRS, in world units: the top's Y, the
    // east-west and north-south radii, and the centre's Y half way between
    // the projected north and south points.
    private static (double TopY, double RadiusX, double RadiusY, double MidY) Ellipse(double metres, double lat, double lon)
    {
        double latR = metres / EarthRadiusMetres / DegToRad;
        double top = Projection.ToWorld(Math.Min(lat + latR, Projection.MaxLatitude), lon).Y;
        double bottom = Projection.ToWorld(Math.Max(lat - latR, -Projection.MaxLatitude), lon).Y;
        double mid = (top + bottom) / 2;
        double lat2 = Projection.ToLatLon(new WorldPoint(0.5, mid)).Lat;
        double lngR = Math.Acos((Math.Cos(latR * DegToRad) - Math.Sin(lat * DegToRad) * Math.Sin(lat2 * DegToRad))
            / (Math.Cos(lat * DegToRad) * Math.Cos(lat2 * DegToRad))) / DegToRad;
        if (double.IsNaN(lngR) || lngR == 0) lngR = latR / Math.Cos(DegToRad * lat);
        return (top, lngR / 360, mid - top, mid);
    }

    // The unit circle, clockwise from north (sin east, cos north).
    private static double[] Unit(Func<double, double> f)
    {
        var values = new double[Segments];
        for (int i = 0; i < Segments; i++) values[i] = f(2 * Math.PI * i / Segments);
        return values;
    }
}
