using System.Runtime.CompilerServices;

namespace OnaPlotter.Services.Places;

/// <summary>
/// The search box's search,
/// <c>MergedPlaceSearchService(OwnPlacesSearch, CachingPlaceSearchService(FallbackPlaceSearchService(Photon, Nominatim)))</c>:
/// the helm's own places and the online geocoders, asked side by side. The own
/// ones come first, as the helm who searches "anchorage cay" almost always means
/// the saved anchorage, not the place of that name across the ocean; they also
/// come at once, however long the link takes for the others.
/// </summary>
/// <param name="own">The helm's stored places.</param>
/// <param name="online">The geocoders.</param>
public sealed class MergedPlaceSearchService(IPlaceSearchService own, IPlaceSearchService online)
{
    /// <summary>What is found, as it comes in: the own places alone if there are
    /// any, then the whole list, in which they keep their positions and the
    /// online hits follow. Nothing is de-duplicated: a saved "Berlin" and the
    /// city are two places. A fault of the online side is thrown after the own
    /// places; a blank query finds nothing.</summary>
    public async IAsyncEnumerable<IReadOnlyList<PlaceResult>> SearchStepsAsync(
        string query, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) yield break;

        var ownSearch = own.SearchAsync(query, ct);
        var onlineSearch = online.SearchAsync(query, ct);
        var ownHits = await ownSearch;
        if (ownHits.Count > 0) yield return ownHits;
        yield return [.. ownHits, .. await onlineSearch];
    }
}
