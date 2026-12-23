using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Radar;

/// <summary>
/// Where a radar picture centres: the antenna position the spokes carry
/// while it is believable, else own boat. A port of <c>plausibleAntenna</c>,
/// <c>metresBetween</c>, <c>_updateAntenna</c> and <c>_anchor</c> in
/// <c>radarLayer.js</c>:
/// <list type="bullet">
/// <item>A spoke position is plausible when finite, on the globe and not
/// the (0, 0) a provider without a fix fills in.</item>
/// <item>Each painting frame hands over its antenna position
/// (<see cref="RadarFrameProcessor.AntennaLatitude"/>); one without a
/// plausible position drops the antenna, so the picture falls back to own
/// boat rather than staying pinned where the radar's feed last was.</item>
/// <item>The antenna is believed only within <see cref="MaxOffsetMetres"/>
/// of own boat (both come from the same navigation feed; a larger gap is a
/// stale or simulated radar position), or when own boat is unknown.</item>
/// </list>
/// Unlike the JS, the distance is the short way round, so an antenna across
/// the antimeridian is believed.
/// The JS also throttles antenna-driven moves (250 ms, and under one
/// screen pixel at an unchanged range nothing moves); those are the map
/// host's, which knows the pixel size. Nothing here allocates.
/// </summary>
public sealed class RadarAntennaAnchor
{
    /// <summary>Largest distance between antenna and own boat that is believed.</summary>
    public const double MaxOffsetMetres = 100;

    // Flat-earth metres per degree of latitude, as the JS.
    public const double MetresPerDegree = 111_320;

    /// <summary>The antenna position held; NaN when there is none.</summary>
    public double Latitude { get; private set; } = double.NaN;

    /// <inheritdoc cref="Latitude"/>
    public double Longitude { get; private set; } = double.NaN;

    public bool HasPosition => !double.IsNaN(Latitude);

    /// <summary>A spoke position worth anchoring on: finite, on the globe,
    /// and not (0, 0).</summary>
    public static bool IsPlausible(double latitude, double longitude)
        => double.IsFinite(latitude) && double.IsFinite(longitude)
           && Math.Abs(latitude) <= 90 && Math.Abs(longitude) <= 180
           && !(latitude == 0 && longitude == 0);

    /// <summary>Flat-earth distance in metres between two nearby points,
    /// exact enough below a few kilometres; the east-west scale is taken at
    /// <paramref name="latitudeB"/>, as the JS does.</summary>
    public static double MetresBetween(double latitudeA, double longitudeA, double latitudeB, double longitudeB)
    {
        double north = (latitudeB - latitudeA) * MetresPerDegree;
        double east = GeoMath.LongitudeDelta(longitudeA, longitudeB) * MetresPerDegree * Math.Cos(latitudeB * Math.PI / 180);
        return Math.Sqrt(north * north + east * east);
    }

    /// <summary>
    /// Takes a painting frame's antenna position (NaN: it carried none).
    /// Returns whether the anchor may have moved, which is when the JS asks
    /// for a reposition: false only when the frame had no plausible
    /// position and none was held.
    /// </summary>
    public bool Update(double latitude, double longitude)
    {
        bool plausible = IsPlausible(latitude, longitude);
        if (!plausible && !HasPosition) return false;
        Latitude = plausible ? latitude : double.NaN;
        Longitude = plausible ? longitude : double.NaN;
        return true;
    }

    /// <summary>
    /// The picture's centre: the antenna when held and within
    /// <see cref="MaxOffsetMetres"/> of own boat (or own boat is unknown),
    /// else own boat; false with neither.
    /// </summary>
    public bool TryGetAnchor(double? boatLatitude, double? boatLongitude, out double latitude, out double longitude)
    {
        bool boatKnown = boatLatitude is not null && boatLongitude is not null;
        if (HasPosition
            && (!boatKnown || MetresBetween(Latitude, Longitude, boatLatitude!.Value, boatLongitude!.Value) <= MaxOffsetMetres))
        {
            latitude = Latitude;
            longitude = Longitude;
            return true;
        }
        latitude = boatLatitude ?? double.NaN;
        longitude = boatLongitude ?? double.NaN;
        return boatKnown;
    }
}
