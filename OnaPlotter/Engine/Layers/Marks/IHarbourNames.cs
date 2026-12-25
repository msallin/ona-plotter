namespace OnaPlotter.Engine.Layers.Marks;

/// <summary>A layer that may name harbours the base map has too.</summary>
public interface IHarbourNames
{
    /// <summary>Whether it shows marinas with their names now.</summary>
    bool NamesMarinas { get; }

    /// <summary>The same for other harbours.</summary>
    bool NamesHarbours { get; }
}
