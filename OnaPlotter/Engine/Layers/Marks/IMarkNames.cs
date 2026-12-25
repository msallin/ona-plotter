namespace OnaPlotter.Engine.Layers.Marks;

/// <summary>Marks whose names show and hide with the vessels' names: a
/// buoy's name is as much clutter in a harbour as a vessel's.</summary>
public interface IMarkNames
{
    /// <summary>Whether the chart shows names at all (see
    /// <see cref="MarkSet{T}.SetNamesShown"/>).</summary>
    void SetNamesShown(bool shown);
}
