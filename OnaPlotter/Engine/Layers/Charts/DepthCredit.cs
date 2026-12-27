using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// What the figures of the electronic charts are in, on the attribution line
/// while a chart that has them is on: the unit, the datum, and that they are no
/// official chart. Once for any number of charts, beside their own credits.
/// </summary>
internal sealed class DepthCredit(MapAttribution attribution)
{
    private Unit _unit = Unit.Meters;
    private bool _isOn;
    private string? _shown;

    /// <summary>Whether a chart with depth figures is on.</summary>
    public void Set(bool on)
    {
        _isOn = on;
        Show();
    }

    /// <summary>The unit of the helm's depths.</summary>
    public void Set(Unit unit)
    {
        _unit = unit;
        Show();
    }

    private void Show()
    {
        string? next = _isOn ? $"S-57 depths in {_unit.Name}, at chart datum; not an official chart" : null;
        // Noted first: the credit is counted even where sending the line throws.
        string? old = _shown;
        _shown = next;
        attribution.Replace(old, next);
    }
}
