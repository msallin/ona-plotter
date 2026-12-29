using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// A WGS84 position together with its <see cref="WorldPoint"/>, projected
/// once. The own-ship figures (COG vector, current arrow, course line,
/// laylines) all start at the frame's fix, which
/// <see cref="MapFrameBuilder"/> copies into each of their records, so
/// the layer projects <see cref="FramePos"/> once per frame and hands the
/// same value to each figure along with its record.
/// </summary>
public readonly struct GeoPosition : IEquatable<GeoPosition>
{
    private readonly WorldPoint _world;
    private readonly bool _isSet;

    /// <exception cref="ArgumentOutOfRangeException">Either coordinate
    /// is NaN or infinite (<see cref="Projection.ToWorld"/>).</exception>
    public GeoPosition(double latDeg, double lonDeg)
    {
        _world = Projection.ToWorld(latDeg, lonDeg);
        Lat = latDeg;
        Lon = lonDeg;
        _isSet = true;
    }

    public double Lat { get; }

    public double Lon { get; }

    /// <summary>The projected position, <c>X</c> not wrapped.</summary>
    /// <exception cref="InvalidOperationException">The value is
    /// <c>default</c>, which is not a position: its (0, 0) world point
    /// is not where lat 0, lon 0 projects to.</exception>
    public WorldPoint World => _isSet
        ? _world
        : throw new InvalidOperationException("default(GeoPosition) is not a position; construct one from a latitude and longitude");

    /// <summary>Same latitude and longitude (<c>0</c> equals
    /// <c>-0</c>).</summary>
    public bool Equals(GeoPosition other) => Lat.Equals(other.Lat) && Lon.Equals(other.Lon);

    public override bool Equals(object? obj) => obj is GeoPosition other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Lat, Lon);
}
