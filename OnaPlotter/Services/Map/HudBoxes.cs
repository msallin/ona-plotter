using OnaPlotter.Engine;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The HUD over the chart as last measured, for a chart that follows the boat:
/// the part it leaves free, and whether something lies over a point.
/// <para>The free part is the largest free rectangle (<see cref="FreeArea"/>),
/// but one that is still free stays until another is
/// <see cref="BetterBy"/> times as large: a readout that grows by a digit must
/// not send the boat from one side of a card to the other and back. Once the HUD
/// has been still for a while (<see cref="Settle"/>), one that holds all of it
/// takes its place too: a banner that came and went leaves no trace.</para>
/// </summary>
public sealed class HudBoxes
{
    /// <summary>How much larger another free rectangle has to be to take the
    /// place of one that is still free.</summary>
    public const double BetterBy = 1.25;

    // Chart sizes from the browser and the engine may round differently.
    private const double SameSizePx = 1;

    // As FreeArea.Find takes it.
    private double[] _measured = [];
    // The largest free part of that measurement.
    private FitInsets _largest;

    /// <summary>What the HUD covers at the chart's edges; none where no free
    /// rectangle holds the boat with its margin
    /// (<see cref="LookAhead.MarginPx"/>).</summary>
    public FitInsets Covered { get; private set; }

    /// <summary>Takes a new measurement, laid out as
    /// <see cref="FreeArea.Find"/> takes it.</summary>
    public void Set(double[] measured)
    {
        if (measured.Length < 2)
        {
            _measured = [];
            Covered = _largest = default;
            return;
        }
        _largest = FreeArea.Find(measured, 2 * LookAhead.MarginPx);
        bool resized = !IsFor(measured[0], measured[1]);
        _measured = measured;
        if (resized || !FreeArea.IsFree(measured, Covered) || Area(_largest) >= BetterBy * Area(Covered)) Covered = _largest;
    }

    /// <summary>Whether the free part can grow where it is
    /// (<see cref="Settle"/>).</summary>
    public bool CanSettle => _largest != Covered
        && _largest.Left <= Covered.Left && _largest.Top <= Covered.Top
        && _largest.Right <= Covered.Right && _largest.Bottom <= Covered.Bottom;

    /// <summary>The HUD has been still for a while: the free part grows to the
    /// largest there is, when that holds all of it.</summary>
    public void Settle()
    {
        if (CanSettle) Covered = _largest;
    }

    /// <summary>Whether the measurement is of a chart of this size; until the
    /// HUD is measured on a resized chart it is not.</summary>
    public bool IsFor(double width, double height) =>
        _measured.Length >= 2 && Math.Abs(_measured[0] - width) <= SameSizePx && Math.Abs(_measured[1] - height) <= SameSizePx;

    /// <summary>Whether something lies within <paramref name="reachPx"/> of
    /// <paramref name="point"/>.</summary>
    public bool Covers(ScreenPoint point, double reachPx) =>
        FreeArea.IsTouched(_measured, point.X - reachPx, point.Y - reachPx, point.X + reachPx, point.Y + reachPx);

    private double Area(FitInsets covered) =>
        (_measured[0] - covered.Left - covered.Right) * (_measured[1] - covered.Top - covered.Bottom);
}
