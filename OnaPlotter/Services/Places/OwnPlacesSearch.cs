using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Models;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Places;

/// <summary>
/// Finds the helm's own waypoints, notes and regions by a part of their
/// name, upper or lower case alike. It reads the resource store at each
/// search, so it finds them as they are now, also without a link to the
/// server.
/// </summary>
public sealed class OwnPlacesSearch(ResourceStore store) : IPlaceSearchService
{
    private const int MaxResults = 10;

    /// <summary>At most <see cref="MaxResults"/>: waypoints first, then notes,
    /// then regions. A search right after the start waits for the store's
    /// first read, or its places would be missing.</summary>
    public async Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        var part = query.Trim();
        if (part.Length == 0) return [];
        if (!store.IsLoaded) await store.RefreshAllAsync(cause: "place-search");
        return Search(part);
    }

    private IReadOnlyList<PlaceResult> Search(string part)
    {
        // The name is matched first: a region's place takes its whole outline.
        return [.. store.Waypoints.Where(w => Matches(w.Name)).Select(TryMapWaypoint)
            .Concat(store.Notes.Where(n => Matches(n.Title)).Select(TryMapNote))
            .Concat(store.Regions.Where(r => Matches(r.Name)).Select(TryMapRegion))
            .OfType<PlaceResult>()
            .Take(MaxResults)];

        bool Matches(string? name) => name?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;
    }

    internal static PlaceResult? TryMapWaypoint(SignalkWaypoint w) =>
        w.Latitude is double lat && w.Longitude is double lon
            ? Place(w.Name, lat, lon, PlaceSource.Waypoint)
            : null;

    internal static PlaceResult? TryMapNote(SignalkNote n) =>
        n.Position is { } at ? Place(n.Title, at.Latitude, at.Longitude, PlaceSource.Note) : null;

    /// <summary>A region is found at the centroid of its first ring, where the
    /// chart marks it too.</summary>
    internal static PlaceResult? TryMapRegion(SignalkRegion r)
    {
        if (r.OuterRings.Count == 0) return null;
        var (lat, lon) = RegionCentroid.Of(r.OuterRings[0]);
        return Place(r.Name, lat, lon, PlaceSource.Region);
    }

    // The source badge carries the type, so the label is the bare name. What
    // is stored past 180 degrees is found where it lies.
    private static PlaceResult? Place(string? name, double lat, double lon, PlaceSource source) =>
        string.IsNullOrWhiteSpace(name) || !ChartPosition.IsValid(lat, lon)
            ? null
            : new PlaceResult(name, name, lat, ChartPosition.WithinHalfTurn(lon), source);
}
