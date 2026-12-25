namespace OnaPlotter.Engine.Layers.Regions;

/// <summary>A region to draw.</summary>
/// <param name="Id">The region's id.</param>
/// <param name="Rings">Its outer rings, <c>[lat, lon]</c> points each.</param>
/// <param name="AreaSqM">The area the popup shows.</param>
/// <param name="Title">Its name, if it has one.</param>
/// <param name="Description">Its description, if it has one.</param>
/// <param name="IsHazard">Draws the red stroke and the warning glyph at the
/// centroid.</param>
/// <param name="CenterLat">With <paramref name="CenterLon"/> and
/// <paramref name="RadiusMeters"/> for a region made as a circle, which the
/// popup describes by centre and radius.</param>
/// <param name="CenterLon">See <paramref name="CenterLat"/>.</param>
/// <param name="RadiusMeters">See <paramref name="CenterLat"/>.</param>
/// <param name="CreatedAtIso">The popup's "Created" line; null shows a
/// dash.</param>
public sealed record RegionSpec(
    string Id,
    IReadOnlyList<double[][]> Rings,
    double AreaSqM,
    string? Title = null,
    string? Description = null,
    bool IsHazard = false,
    double? CenterLat = null,
    double? CenterLon = null,
    double? RadiusMeters = null,
    string? CreatedAtIso = null);
