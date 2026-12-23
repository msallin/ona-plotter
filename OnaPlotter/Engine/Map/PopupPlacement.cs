namespace OnaPlotter.Engine.Map;

/// <summary>How a placed box sits against its anchor.</summary>
[Flags]
public enum PopupSide
{
    /// <summary>A popup above its anchor, the tip under it pointing down.</summary>
    Above = 0,

    /// <summary>A popup below its anchor, the tip over it pointing up: there
    /// was no room above.</summary>
    Below = 1,

    /// <summary>The tip is not drawn: the box was kept on screen away from
    /// its anchor (an anchor off screen, or no room on either side).</summary>
    TipHidden = 2,

    /// <summary>A tooltip left of its anchor: there was no room right.</summary>
    Left = 4,
}

/// <summary>Where a box goes, in whole CSS px of the chart: its top-left
/// corner, the tip's x from the box's left edge (popups), and its
/// <see cref="PopupSide"/>.</summary>
public readonly record struct PopupBox(double X, double Y, double TipX, PopupSide Side);

/// <summary>How far the HUD reaches into the chart from its top and bottom
/// edges, CSS px, over some stretch of it (<see cref="HudBands.Over"/>).</summary>
public readonly record struct ViewInsets(double Top, double Bottom);

/// <summary>
/// The HUD over the chart, one band per element (the corner card stacks, the
/// control bar): the x range it covers and how far it reaches in from its
/// edge. A box keeps out of the bands over its own x range only, so a card
/// stack in one corner takes no room from a box in the other. Reused in
/// place: neither <see cref="Set"/> nor <see cref="Over"/> allocates.
/// </summary>
public sealed class HudBands
{
    /// <summary>The elements at the top edge, first in the order the page
    /// reports them (<c>TOP_HUD</c> in <c>glPopup.js</c>).</summary>
    public const int TopCount = 2;

    /// <summary>All elements: the top ones, then the bottom ones
    /// (<c>BOTTOM_HUD</c>).</summary>
    public const int Count = 6;

    /// <summary>Numbers per element: left, right, depth.</summary>
    public const int Stride = 3;

    private readonly double[] _bands = new double[Count * Stride];

    /// <summary>Takes every element's band (<see cref="Count"/> times left,
    /// right, depth; a depth of 0 for one not shown). True when one changed;
    /// a number that is not finite counts as 0.</summary>
    public bool Set(ReadOnlySpan<double> bands)
    {
        if (bands.Length != _bands.Length)
            throw new ArgumentException($"expected {_bands.Length} numbers, got {bands.Length}", nameof(bands));
        bool changed = false;
        for (int i = 0; i < bands.Length; i++)
        {
            double value = double.IsFinite(bands[i]) ? bands[i] : 0;
            changed |= value != _bands[i];
            _bands[i] = value;
        }
        return changed;
    }

    /// <summary>The deepest bands over <paramref name="left"/> to
    /// <paramref name="right"/>.</summary>
    public ViewInsets Over(double left, double right)
    {
        double top = 0, bottom = 0;
        for (int slot = 0; slot < Count; slot++)
        {
            var band = _bands.AsSpan(slot * Stride, Stride);
            if (band[0] >= right || band[1] <= left) continue;
            if (slot < TopCount) top = Math.Max(top, band[2]);
            else bottom = Math.Max(bottom, band[2]);
        }
        return new ViewInsets(top, bottom);
    }
}

/// <summary>
/// Places the anchored boxes of the popup host (<c>MapPopupHost</c>) in
/// screen space, the chart's CSS px, upright whatever the bearing.
/// <list type="bullet">
/// <item><b>A popup</b> opens above its anchor, centred on it, the tip's point
/// <see cref="TipPx"/> under the box and the given gap above the anchor, as
/// Leaflet's popup does. Without room above (the HUD's top band, the
/// viewport's edge) it opens below with the tip on top; with room on
/// neither side, on the side with more. A box on its anchor keeps its side
/// until it misses the room there, a HUD band beside it included, by more
/// than <see cref="FlipPx"/>, and goes back above once it fits there, so a
/// boat's roll or a gliding target does not flip it to and fro. It is kept
/// <see cref="PadPx"/> inside the viewport and out of the HUD bands
/// over its x range (<see cref="HudBands"/>); taller than the room between
/// the bands, it gives them up and keeps to the viewport alone; the tip
/// slides along the edge to stay on the anchor, and is hidden once the box
/// had to leave the anchor.</item>
/// <item><b>A tooltip</b> sits right of its anchor, centred on it, the given
/// offset away (Leaflet's <c>direction: 'right'</c>), or left of it when it
/// does not fit right; kept inside the same bounds.</item>
/// <item><b>Auto-pan</b> (<see cref="AutoPan"/>) is the view's move that
/// lets a popup sit above its anchor, for the popups Leaflet pans for.</item>
/// </list>
/// Pure and allocation free: the popup layer calls it on every frame the
/// anchor or the box moved.
/// </summary>
public static class PopupPlacement
{
    /// <summary>From the box's edge to the tip's point: Leaflet's 17 px tip
    /// square turned 45° in its 20 px clip, 1 px over the box.</summary>
    public const double TipPx = 13;

    /// <summary>Half the tip's base plus the box's corner radius: how close
    /// to the box's corner the tip may slide.</summary>
    public const double TipInsetPx = 22;

    /// <summary>The least gap between a box and the viewport's edges or a
    /// HUD band.</summary>
    public const double PadPx = 8;

    /// <summary>How far a popup may reach into the padding before it leaves
    /// the side it is on; less than <see cref="PadPx"/>, so it never touches
    /// the edge or the HUD.</summary>
    public const double FlipPx = 6;

    /// <summary>How far off its anchor a box may be kept before its tip is
    /// hidden, CSS px.</summary>
    private const double AttachedPx = 0.5;

    /// <summary>The popup's box (<paramref name="width"/> by
    /// <paramref name="height"/>, without its tip) for an anchor at
    /// <paramref name="anchor"/>, its tip's point <paramref name="gapPx"/>
    /// from it, in a <paramref name="viewWidth"/> by
    /// <paramref name="viewHeight"/> chart. <paramref name="previous"/> is
    /// the side it was placed on last, null for a new box.</summary>
    public static PopupBox Popup(ScreenPoint anchor, double gapPx, double width, double height,
        double viewWidth, double viewHeight, HudBands hud, PopupSide? previous = null)
    {
        double x = Horizontal(anchor.X - width / 2, width, viewWidth);
        var (top, bottom) = Band(x, width, height, viewHeight, hud, PadPx);

        double aboveY = anchor.Y - gapPx - TipPx - height;
        double belowY = anchor.Y + gapPx + TipPx;
        bool wasBelow = previous is { } last && (last & PopupSide.Below) != 0;
        bool fitsAbove = Fits(aboveY, height, top, bottom);
        bool fitsBelow = Fits(belowY, height, top, bottom);
        if (!fitsAbove && previous is { } on && (on & PopupSide.TipHidden) == 0)
        {
            // On its anchor: the side it is on may reach into the padding.
            var room = Band(x, width, height, viewHeight, hud, PadPx - FlipPx);
            bool keeps = Fits(wasBelow ? belowY : aboveY, height, room.Top - FlipPx, room.Bottom + FlipPx);
            fitsBelow |= keeps && wasBelow;
            fitsAbove = keeps && !wasBelow;
        }
        double bias = previous is null ? 0 : wasBelow ? FlipPx : -FlipPx;
        bool below = !fitsAbove && (fitsBelow || bottom - belowY + bias > aboveY + height - top);
        double wanted = below ? belowY : aboveY;
        double y = fitsAbove || fitsBelow ? wanted : Math.Max(top, Math.Min(wanted, bottom - height));

        double tipWanted = anchor.X - x;
        double tipX = Math.Clamp(tipWanted, Math.Min(TipInsetPx, width / 2), Math.Max(width - TipInsetPx, width / 2));
        bool attached = Math.Abs(y - wanted) <= AttachedPx && Math.Abs(tipX - tipWanted) <= AttachedPx;
        var side = (below ? PopupSide.Below : PopupSide.Above) | (attached ? 0 : PopupSide.TipHidden);
        return new PopupBox(Math.Round(x), Math.Round(y), Math.Round(tipX), side);
    }

    /// <summary>
    /// Leaflet's <c>autoPan</c> (<c>Popup._adjustPan</c>): how far to move the
    /// view (CSS px along the screen axes, the chart moving the other way,
    /// <see cref="CameraAnimator.PanBy"/>) for the popup to fit above its
    /// anchor, tip included, inside the same bounds <see cref="Popup"/> keeps
    /// it in; zero when it fits. Not rounded, so the popup is on its anchor
    /// once the pan ends. Where it cannot fit, its top-left wins, as
    /// Leaflet's.
    /// </summary>
    public static ScreenPoint AutoPan(ScreenPoint anchor, double gapPx, double width, double height,
        double viewWidth, double viewHeight, HudBands hud)
    {
        double left = anchor.X - width / 2, right = left + width;
        double boxTop = anchor.Y - gapPx - TipPx - height;
        double dx = 0;
        if (right > viewWidth - PadPx) dx = right - (viewWidth - PadPx);
        if (left - dx < PadPx) dx = left - PadPx;

        // The bands over the box where the pan along x leaves it.
        var (top, bottom) = Band(Horizontal(left - dx, width, viewWidth), width, height, viewHeight, hud, PadPx);
        double dy = 0;
        if (anchor.Y > bottom) dy = anchor.Y - bottom;
        if (boxTop - dy < top) dy = boxTop - top;
        return new ScreenPoint(dx, dy);
    }

    /// <summary>The tooltip's box for an anchor at <paramref name="anchor"/>,
    /// <paramref name="offsetPx"/> right of it (or left), centred on it.</summary>
    public static PopupBox Tooltip(ScreenPoint anchor, double offsetPx, double width, double height,
        double viewWidth, double viewHeight, HudBands hud)
    {
        double x = anchor.X + offsetPx;
        var side = PopupSide.Above;
        if (x + width > viewWidth - PadPx && anchor.X - offsetPx - width >= PadPx)
        {
            x = anchor.X - offsetPx - width;
            side = PopupSide.Left;
        }
        x = Horizontal(x, width, viewWidth);
        var (top, bottom) = Band(x, width, height, viewHeight, hud, PadPx);
        double y = Math.Max(top, Math.Min(anchor.Y - height / 2, bottom - height));
        return new PopupBox(Math.Round(x), Math.Round(y), 0, side);
    }

    // Whether a box at y keeps within the bounds. The tolerance is the
    // arithmetic's: an auto-pan leaves the box exactly on them.
    private static bool Fits(double y, double height, double top, double bottom) =>
        y >= top - AttachedPx && y + height <= bottom + AttachedPx;

    // The top and bottom a box at x keeps within: out of the HUD bands over
    // it or closer than besidePx beside it when it fits between them, else
    // the viewport's padded edges.
    private static (double Top, double Bottom) Band(double x, double width, double height, double viewHeight,
        HudBands hud, double besidePx)
    {
        var insets = hud.Over(x - besidePx, x + width + besidePx);
        double top = PadPx + insets.Top;
        double bottom = viewHeight - PadPx - insets.Bottom;
        return bottom - top >= height ? (top, bottom) : (PadPx, viewHeight - PadPx);
    }

    // The left edge kept inside the padded viewport; a box wider than it
    // starts at its left.
    private static double Horizontal(double x, double width, double viewWidth)
    {
        double right = viewWidth - PadPx - width;
        return right < PadPx ? PadPx : Math.Clamp(x, PadPx, right);
    }
}
