namespace OnaPlotter.Utilities;

/// <summary>A depth as a chart writes it (<see cref="Unit.DepthFigure"/>).</summary>
/// <param name="Whole">The whole units, without a sign.</param>
/// <param name="Tenth">The tenth, -1 where none is written.</param>
/// <param name="IsDrying">Above chart datum.</param>
public readonly record struct DepthFigure(int Whole, int Tenth, bool IsDrying);
