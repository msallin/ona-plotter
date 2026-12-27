namespace OnaPlotter.Engine.Map.Labels;

/// <summary>Two sets of obstacles as one.</summary>
internal sealed class BothObstacles(IVersionedObstacles first, IVersionedObstacles second) : IVersionedObstacles
{
    // Each only counts up, so their sum changes whenever one of them does.
    public long ObstacleVersion => first.ObstacleVersion + second.ObstacleVersion;

    public void AddObstaclesTo(LabelGrid grid)
    {
        first.AddObstaclesTo(grid);
        second.AddObstaclesTo(grid);
    }
}
