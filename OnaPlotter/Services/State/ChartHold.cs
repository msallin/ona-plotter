namespace OnaPlotter.Services.State;

/// <summary>
/// Whether the helm is at something the chart must hold still for: a dialog, a
/// menu, a drawer or an edit, on the Map page or in the layout around it. Each
/// holds the chart for as long as it is on the page, by the
/// <c>&lt;HoldsChart /&gt;</c> in its markup. The Map page tells the engine
/// (<c>IViewLayer.SetHelmBusy</c>).
/// </summary>
public sealed class ChartHold
{
    private int _holders;

    /// <summary>At least one of them is open.</summary>
    public bool IsHeld => _holders > 0;

    /// <summary>Raised when <see cref="IsHeld"/> changed.</summary>
    public event Action? Changed;

    /// <summary>One more; it calls <see cref="Release"/> once.</summary>
    public void Hold()
    {
        if (++_holders == 1) Changed?.Invoke();
    }

    /// <summary>One less.</summary>
    public void Release()
    {
        if (_holders == 0) throw new InvalidOperationException("nothing holds the chart");
        if (--_holders == 0) Changed?.Invoke();
    }
}
