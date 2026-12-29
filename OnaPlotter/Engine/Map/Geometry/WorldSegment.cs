namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>A straight line between two world points: straight on the
/// Mercator plane.</summary>
public readonly record struct WorldSegment(WorldPoint Start, WorldPoint End);
