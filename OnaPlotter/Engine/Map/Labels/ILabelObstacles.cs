namespace OnaPlotter.Engine.Map.Labels;

/// <summary>What a <see cref="LabelPass"/> places its labels around.</summary>
internal interface ILabelObstacles
{
    /// <summary>Adds the boxes, for the camera the pass starts with.</summary>
    void AddObstaclesTo(LabelGrid grid);
}

/// <summary>Obstacles that say when they changed, so that nobody asks for
/// them again without need.</summary>
internal interface IVersionedObstacles : ILabelObstacles
{
    /// <summary>Changes whenever the obstacles do, a move of the camera
    /// aside.</summary>
    long ObstacleVersion { get; }
}
