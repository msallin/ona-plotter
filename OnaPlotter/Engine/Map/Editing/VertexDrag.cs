using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Editing;

/// <summary>
/// The vertex an edit session is dragging and where it started. The
/// start is the drag ghost's position: the helm sees "how far from where
/// it was" as the distance from it (<see cref="DeltaMeters"/>). The
/// default value is "no drag". Held as a mutable field of its session and
/// changed in place, never copied.
/// </summary>
internal struct VertexDrag
{
    // Index + 1, so the zero default reads as "no drag".
    private int _indexPlusOne;

    public readonly bool IsActive => _indexPlusOne != 0;

    /// <summary>The dragged vertex, or -1 with no drag.</summary>
    public readonly int Index => _indexPlusOne - 1;

    public double OriginLat { readonly get; private set; }

    public double OriginLon { readonly get; private set; }

    public void Begin(int index, double lat, double lon)
    {
        _indexPlusOne = index + 1;
        OriginLat = lat;
        OriginLon = lon;
    }

    public void End() => this = default;

    /// <summary>Great-circle distance from the drag's start to the given
    /// position, 0 with no drag.</summary>
    public readonly double DeltaMeters(double lat, double lon) =>
        IsActive ? GeoMath.HaversineMeters(OriginLat, OriginLon, lat, lon) : 0.0;
}
