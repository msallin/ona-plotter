using OnaPlotter.Engine.Map;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The X extent of the marks a layer has drawn, each in one world copy, so a
/// camera move that can show none of them in another copy is told without
/// looking at the marks: every other copy lies a world or more to the side.
/// </summary>
internal struct DrawnCopies
{
    /// <summary>How far, in CSS px, a mark reaches from its position: the
    /// largest symbol with its label.</summary>
    public const double ReachPx = 256;

    private double _minX;
    private double _maxX;

    /// <summary>Forgets every mark.</summary>
    public void Clear()
    {
        _minX = double.PositiveInfinity;
        _maxX = double.NegativeInfinity;
    }

    /// <summary>Adds a mark drawn at <paramref name="x"/>.</summary>
    public void Add(double x)
    {
        _minX = Math.Min(_minX, x);
        _maxX = Math.Max(_maxX, x);
    }

    /// <summary>Whether <paramref name="camera"/> may show a mark in another
    /// copy than the one it is drawn in. False is certain; true asks for a
    /// look at each mark.</summary>
    public readonly bool MayMove(MapCamera camera)
    {
        var (left, right) = new ViewBox(camera).SpanX(ReachPx);
        return _maxX - 1 >= left || _minX + 1 <= right;
    }
}
