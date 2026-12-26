namespace OnaPlotter.Engine.Charts;

/// <summary>What there is to say about an electronic chart in the view, the more
/// serious the higher.</summary>
// When adding one, word it in ChartNoticeChip.
public enum ChartNoticeKind : byte
{
    None,
    /// <summary>The view is in the chart's bounds, but zoomed out so far that it
    /// is not drawn.</summary>
    BelowFirstZoom,
    /// <summary>Some of it is drawn about twice as large as its data are made
    /// for, or more.</summary>
    Enlarged,
    /// <summary>Tiles in view, or some of their areas, could not be fetched or
    /// read, and nobody knows what they show.</summary>
    PartsMissing,
    /// <summary>The buoys, lights and hazards of the chart could not be
    /// drawn.</summary>
    MarksMissing,
    /// <summary>Whether any of these is so could not be found out.</summary>
    Unchecked,
}

/// <summary>The one notice for the view.</summary>
/// <param name="Factor">About how many times too large the most enlarged place
/// is, a power of 2 as its tile is so many zooms too coarse; 1 for the other
/// kinds.</param>
public readonly record struct ChartNotice(ChartNoticeKind Kind, int Factor = 1) : IComparable<ChartNotice>
{
    public static ChartNotice None => new(ChartNoticeKind.None);

    /// <summary>By how serious it is.</summary>
    public int CompareTo(ChartNotice other) =>
        Kind != other.Kind ? Kind.CompareTo(other.Kind) : Factor.CompareTo(other.Factor);

    public static ChartNotice Worse(ChartNotice a, ChartNotice b) => a.CompareTo(b) >= 0 ? a : b;
}
