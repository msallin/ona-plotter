using OnaPlotter.Models;

namespace OnaPlotter.Services.Map;

/// <summary>What the Crow's Nest layer draws.</summary>
/// <param name="Twin">The OSM POI this mark stands for as well.</param>
public sealed record CrowsNestMark(CrowsNestPoint Point, MarinePoiPayload? Twin)
{
    /// <summary>The point's name, else that of the POI it stands for.</summary>
    public string? Name => Point.Name ?? (string.IsNullOrEmpty(Twin?.Name) ? null : Twin.Name);
}
