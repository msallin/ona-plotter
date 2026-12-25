namespace OnaPlotter.Engine.Map.Labels;

/// <summary>What a <see cref="LabelPass"/> places its labels around.</summary>
internal interface ILabelObstacles
{
    /// <summary>Adds the boxes, for the camera the pass starts with.</summary>
    void AddObstaclesTo(LabelGrid grid);
}
