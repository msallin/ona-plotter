using OnaPlotter.Models;

namespace OnaPlotter.Services.Map;

/// <summary>What the Crow's Nest layer draws.</summary>
/// <param name="Twin">The OSM POI this mark stands for as well.</param>
public sealed record CrowsNestMark(CrowsNestPoint Point, MarinePoiPayload? Twin);
