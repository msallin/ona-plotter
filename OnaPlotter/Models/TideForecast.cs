namespace OnaPlotter.Models;

/// <summary>One predicted high or low water from the Signal K
/// <c>tides</c> resource.</summary>
public readonly record struct TideExtreme(DateTime TimeUtc, double Level, bool IsLow);

/// <summary>
/// The coming tide extremes (about 7 days) from
/// <c>/signalk/v2/api/resources/tides</c>, as served by signalk-tides and
/// signalk-tides-api. Levels are metres above <see cref="Datum"/>, which
/// differs between providers, so they are only compared with the
/// <c>environment.tide.*</c> heights after
/// <see cref="Utilities.TidePrediction"/> has checked the two describe the
/// same tide. <see cref="Extremes"/> is sorted by time.
/// </summary>
public sealed record TideForecast(
    string? Datum,
    string? StationName,
    IReadOnlyList<TideExtreme> Extremes)
{
    // Value equality over the extremes too (a record compares the list
    // by reference), so a refetch returning the same forecast is not
    // reported as a change.
    public bool Equals(TideForecast? other) =>
        other is not null
        && Datum == other.Datum
        && StationName == other.StationName
        && Extremes.SequenceEqual(other.Extremes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Datum);
        hash.Add(StationName);
        foreach (var e in Extremes) hash.Add(e);
        return hash.ToHashCode();
    }
}
