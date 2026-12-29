using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// How a region's ring of [lat, lon] corners is read: the one rule for the
/// chart that draws it and the hazard alarm that tests the boat against it,
/// so the alarm sounds where the chart shows the hazard.
///
/// <para><b>The antimeridian.</b> Longitudes do not say which way round an
/// edge goes. It goes the short way, so a ring from 179 to -179 is two
/// degrees wide; an edge of exactly 180 degrees goes as given. The whole
/// ring is read in the longitudes as given only where the short way makes no
/// shape of it: it does not come back to its first corner (it winds round a
/// pole), or it is given as round the world and folds to nothing (a band
/// from -180 to 180).</para>
///
/// <para>An edge meant to be longer than 180 degrees therefore needs a
/// corner on its way: nothing tells a box from -100 to 100 from one of 160
/// degrees over the antimeridian, or a box from -179.99 to 179.99 from a
/// harbour there. A ring whose edges are all shorter keeps its longitudes to
/// the bit.</para>
///
/// <para><b>The edges</b> are straight on the chart, so on the Mercator
/// plane, not in degrees: at 54 degrees the two are 200 m apart in the
/// middle of an edge of one degree.</para>
///
/// <para>A corner that is missing, short or not finite is passed over here,
/// its neighbours joined, so <see cref="Contains"/> goes by what is left of
/// the ring; the chart does not draw such a ring at all. A region read from
/// the server never has one (<see cref="IsOutline"/>).</para>
/// </summary>
/// <param name="ShortWay">Whether the edges go the short way, else as given.</param>
/// <param name="West">The least longitude, unwrapped from the first corner.</param>
/// <param name="East">The greatest.</param>
public readonly record struct RegionRing(bool ShortWay, double West, double East)
{
    // A ring wider than this many degrees, or this far round, is no region
    // of a chart.
    private const double MaxWidth = 720;
    private const double MaxLongitude = 36_000;
    // Latitudes nearer than this are compared as they are drawn.
    private const double LatitudeMargin = 1e-9;
    // The area, as a share of the area as given, below which a ring folded.
    private const double FoldedArea = 1e-12;
    // The sine of the angle below which a corner is on a line, for the
    // rounding of its degrees.
    private const double OnLine = 1e-9;

    /// <summary>Whether the ring is of a size, and in a place, a chart can
    /// have.</summary>
    public bool IsUsable => East - West <= MaxWidth && West >= -MaxLongitude && East <= MaxLongitude;

    /// <summary>Reads a ring; closed implicitly, it may repeat its first
    /// corner.</summary>
    public static RegionRing Of(ReadOnlySpan<double[]> ring)
    {
        var reader = new Reader();
        foreach (var corner in ring) if (IsCorner(corner)) reader.Add(corner[0], corner[1]);
        return reader.Ring;
    }

    /// <summary>Reads a ring held otherwise than as [lat, lon] rows, corner
    /// by corner, all of them finite.</summary>
    public struct Reader
    {
        private bool _started;
        private double _first, _lat0, _previous, _previousRaw, _previousLat, _turn;
        private double _shortArea, _rawArea;
        private double _west, _east, _rawWest, _rawEast;

        public void Add(double lat, double raw)
        {
            if (!_started)
            {
                _started = true;
                (_first, _lat0, _previous, _previousRaw, _previousLat) = (raw, lat, raw, raw, lat);
                (_west, _east, _rawWest, _rawEast) = (raw, raw, raw, raw);
                return;
            }
            _turn += ShortTurn(raw, _previousRaw);
            double lon = raw + _turn;
            // Twice the areas, each about the first corner.
            _shortArea += (_previous - _first) * (lat - _lat0) - (lon - _first) * (_previousLat - _lat0);
            _rawArea += (_previousRaw - _first) * (lat - _lat0) - (raw - _first) * (_previousLat - _lat0);
            (_west, _east) = (Math.Min(_west, lon), Math.Max(_east, lon));
            (_rawWest, _rawEast) = (Math.Min(_rawWest, raw), Math.Max(_rawEast, raw));
            (_previous, _previousRaw, _previousLat) = (lon, raw, lat);
        }

        /// <summary>The ring of the corners added.</summary>
        public readonly RegionRing Ring
        {
            get
            {
                if (!_started) return new(true, double.PositiveInfinity, double.NegativeInfinity);
                bool closes = _turn + ShortTurn(_first, _previousRaw) == 0;
                // A narrower ring of no area is a figure eight over the antimeridian.
                bool folds = _rawEast - _rawWest >= 360 && _rawArea != 0 && Math.Abs(_shortArea) <= FoldedArea * Math.Abs(_rawArea);
                return closes && !folds ? new(true, _west, _east) : new(false, _rawWest, _rawEast);
            }
        }
    }

    /// <summary>What the edge from the longitude <paramref name="previous"/>
    /// to <paramref name="lon"/>, both as given, adds to the turns: a
    /// corner's longitude is its own plus the sum of them so far.</summary>
    public double Turn(double lon, double previous) => ShortWay ? ShortTurn(lon, previous) : 0;

    /// <summary>
    /// Whether a position is in a ring, in whichever turn round the world
    /// the ring is given. By the even-odd rule, as the chart fills it; a
    /// position on the ring's southern or western edge is inside. False for a
    /// ring of fewer than three corners, and for a position further round than a
    /// chart has.
    /// </summary>
    public static bool Contains(double[][]? ring, double lat, double lon)
    {
        if (ring is null || ring.Length < 3 || !double.IsFinite(lat) || !(Math.Abs(lon) <= MaxLongitude)
            || !Reaches(ring, lat)) return false;
        var reading = Of(ring);
        if (!reading.IsUsable) return false;
        double turn = lon + 360 * Math.Ceiling((reading.West - lon) / 360);
        for (; turn <= reading.East; turn += 360)
        {
            if (reading.Holds(ring, lat, turn)) return true;
        }
        return false;
    }

    // Whether the ring has corners on both sides of a latitude, or at it:
    // most hazards are far from the boat, and not read any further.
    private static bool Reaches(double[][] ring, double lat)
    {
        bool above = false, below = false;
        foreach (var corner in ring)
        {
            if (!IsCorner(corner)) continue;
            above |= corner[0] >= lat - LatitudeMargin;
            below |= corner[0] <= lat + LatitudeMargin;
            if (above && below) return true;
        }
        return false;
    }

    private bool Holds(double[][] ring, double lat, double lon)
    {
        bool inside = false, onChart = Math.Abs(lat) < Projection.MaxLatitude;
        double y = Height(lat, onChart);
        double lat1 = 0, lon1 = 0, raw1 = 0, turn = 0;
        double[]? first = null;
        for (int i = 0; i <= ring.Length; i++)
        {
            var corner = i == ring.Length ? first : ring[i];
            if (!IsCorner(corner)) continue;
            double lat2 = corner![0], raw2 = corner[1];
            if (first is null)
            {
                first = corner;
                (lat1, lon1, raw1) = (lat2, raw2, raw2);
                continue;
            }
            turn += Turn(raw2, raw1);
            double lon2 = raw2 + turn;
            // Only an edge that may cross the latitude is projected.
            if (Math.Max(lat1, lat2) >= lat - LatitudeMargin && Math.Min(lat1, lat2) <= lat + LatitudeMargin)
                inside ^= EvenOdd.Crosses(lon2, Height(lat2, onChart), lon1, Height(lat1, onChart), lon, y);
            (lat1, lon1, raw1) = (lat2, lon2, raw2);
        }
        return inside;
    }

    // How far north a latitude is on the chart, in world units; in degrees
    // for a position beyond the chart's edge, where all heights are one.
    private static double Height(double lat, bool onChart) => onChart ? -Projection.ToWorld(lat, 0).Y : lat;

    /// <summary>Whether a corner has a finite latitude and longitude.</summary>
    public static bool IsCorner(double[]? corner) =>
        corner is { Length: >= 2 } && double.IsFinite(corner[0]) && double.IsFinite(corner[1]);

    /// <summary>Whether a ring as the server gives it can be a region's
    /// outline: every corner a position on the globe, not all of them on one
    /// line, and of a size a chart can have. A bent line there and back
    /// passes: the chart draws it, though there is nothing in it.</summary>
    public static bool IsOutline([NotNullWhen(true)] double[][]? ring)
    {
        if (ring is null || ring.Length < 3) return false;
        foreach (var corner in ring)
        {
            if (!IsCorner(corner) || Math.Abs(corner[0]) > 90) return false;
        }
        var reading = Of(ring);
        if (!reading.IsUsable) return false;
        double lat0 = ring[0][0], lon0 = ring[0][1], previous = lon0, turn = 0, north = 0, east = 0;
        foreach (var corner in ring)
        {
            turn += reading.Turn(corner[1], previous);
            previous = corner[1];
            double y = corner[0] - lat0, x = corner[1] + turn - lon0;
            // The line goes through the first corner and the next that differs.
            if (north == 0 && east == 0) (north, east) = (y, x);
            else if (Math.Abs(north * x - east * y) > OnLine * Math.Sqrt((north * north + east * east) * (x * x + y * y)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Extracts every outer ring from a GeoJSON Polygon or MultiPolygon
    /// <c>coordinates</c> element. Output rings are in
    /// <c>[lat, lon]</c> order and do NOT include holes. Returns an
    /// empty list for geometry types we don't understand.
    /// A ring that is no outline (<see cref="IsOutline"/>) is left
    /// out whole, and its polygon's JSON put in <paramref name="unread"/>:
    /// leaving out only its bad vertex would distort the polygon (a hazard
    /// would lose a corner).
    /// </summary>
    internal static List<double[][]> ExtractOuterRings(JsonElement coords, string? geometryType,
        out IReadOnlyList<string> unread)
    {
        var result = new List<double[][]>();
        List<string>? bad = null;
        if (coords.ValueKind == JsonValueKind.Array)
        {
            if (geometryType == "Polygon") Add(coords);
            else if (geometryType == "MultiPolygon")
            {
                foreach (var polygon in coords.EnumerateArray()) Add(polygon);
            }
        }
        unread = bad ?? (IReadOnlyList<string>)[];
        return result;

        void Add(JsonElement polygon)
        {
            var ring = polygon.ValueKind == JsonValueKind.Array && polygon.GetArrayLength() > 0
                ? ParseRing(polygon[0])
                : null;
            if (IsOutline(ring)) result.Add(ring);
            else (bad ??= []).Add(polygon.GetRawText());
        }
    }

    // Null when a coordinate is not a [lon, lat] number pair.
    private static double[][]? ParseRing(JsonElement ring)
    {
        if (ring.ValueKind != JsonValueKind.Array) return null;
        var corners = new double[ring.GetArrayLength()][];
        int n = 0;
        foreach (var coord in ring.EnumerateArray())
        {
            if (coord.ToLatLonPoint() is not { } p) return null;
            corners[n++] = [p.Latitude, p.Longitude]; // swap to [lat, lon]
        }
        return corners;
    }

    // Whole turns only, none for a step within 180.
    private static double ShortTurn(double lon, double previous) => -360 * Math.Round((lon - previous) / 360);
}
