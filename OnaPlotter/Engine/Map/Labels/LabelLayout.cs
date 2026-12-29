using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Map.Labels;

/// <summary>
/// The box rules the Danger stage (<see cref="DangerLabels"/>), the budgeted
/// pass (<see cref="LabelPass"/>), the per-frame composition in
/// <see cref="LabelPlacer"/> and <see cref="LowerLabelPlacer"/> share, so a
/// label is the same box in all of them.
/// Boxes are CSS pixels in screen axes; a padded box is the label grown by
/// half the gap on every side, so two padded boxes that do not overlap keep
/// <see cref="LabelPlacer.GapPx"/> between their labels.
/// </summary>
internal static class LabelLayout
{
    public const double HalfGap = LabelPlacer.GapPx / 2;

    /// <summary>Owner of an obstacle no label may ignore.</summary>
    public const int NoOwner = -1;

    /// <summary>Owner of a symbol several candidates share (targets on one
    /// spot): none of them may ignore it, since it is also the others'.</summary>
    public const int SharedOwner = -2;

    /// <summary>A source's <see cref="ILabelSource.DangerCount"/>, clamped
    /// to its candidates (a source that overstates it costs a longer scan,
    /// never a read past the end).</summary>
    public static int DangerPrefix(ILabelSource source, int candidates) => Math.Clamp(source.DangerCount, 0, candidates);

    /// <summary>Whether the Danger stage handles a (valid) candidate: a
    /// never-dropped label, or a symbol it reserves.</summary>
    public static bool IsDangerStage(in LabelCandidate c) =>
        c.Priority.IsNeverDropped() || (c.SymbolSizePx > 0 && c.Priority.ProtectsSymbol());

    /// <summary>
    /// Whether a candidate can be used at all: a defined priority, alignment
    /// and look, finite numbers, a non-negative symbol, and text (empty only
    /// for a symbol-only candidate, which needs a symbol). Anything else is a
    /// bug in its source; the placer skips and counts it.
    /// </summary>
    public static bool IsValid(in LabelCandidate c) =>
        (uint)c.Priority < LabelPriorities.Count
        && c.Align is LabelAlign.Right or LabelAlign.Center or LabelAlign.Above
        && (uint)c.Look < LabelLookSet.Count
        && c.Text is not null
        && double.IsFinite(c.Anchor.X) && double.IsFinite(c.Anchor.Y)
        && float.IsFinite(c.OffsetXPx) && float.IsFinite(c.OffsetYPx)
        && float.IsFinite(c.AsideYPx) && c.AsideYPx >= 0
        && float.IsFinite(c.SymbolSizePx) && c.SymbolSizePx >= 0
        && (c.Text.Length > 0 || c.SymbolSizePx > 0);

    /// <summary>A label's anchor in the world copy it is drawn in: where its
    /// source placed it, else the copy the camera shows.</summary>
    public static WorldPoint DrawnAnchor(WorldPoint anchor, bool isPlaced, MapCamera camera) =>
        isPlaced ? anchor : WorldWrap.NearView(anchor, camera);

    /// <summary>A candidate that reserves its symbol and draws no label.</summary>
    public static bool IsSymbolOnly(in LabelCandidate c) => c.Text.Length == 0;

    /// <summary>A candidate's measured size, when the metrics have one a box
    /// can be made of: finite, with an area.</summary>
    public static bool TryMeasure(ILabelMetrics metrics, in LabelCandidate c, out float width, out float height) =>
        metrics.TryMeasure(c.Text, c.Look, out width, out height)
        && float.IsFinite(width) && float.IsFinite(height) && width > 0 && height > 0;

    /// <summary>
    /// Top-left of the label box relative to the anchor's screen point.
    /// Example: Right, offset (18, 0), 80 x 14 gives (18, -7); Above,
    /// offset (0, -6), 60 x 28 gives (-30, -34).
    /// </summary>
    public static (float Left, float Top) BoxOffset(in LabelCandidate c, float width, float height) => c.Align switch
    {
        LabelAlign.Right => (c.OffsetXPx, c.OffsetYPx - height / 2),
        LabelAlign.Center => (c.OffsetXPx - width / 2, c.OffsetYPx - height / 2),
        LabelAlign.Above => (c.OffsetXPx - width / 2, c.OffsetYPx - height),
        _ => throw new ArgumentOutOfRangeException(nameof(c), c.Align, "IsValid lets only the defined alignments through"),
    };

    /// <summary>The square a protected symbol covers, centred on the anchor.</summary>
    public static LabelBox Symbol(ScreenPoint anchor, float sizePx, int owner)
    {
        double half = sizePx / 2.0;
        return new LabelBox(anchor.X - half, anchor.Y - half, anchor.X + half, anchor.Y + half, owner);
    }

    /// <summary>The box of a placed label with its anchor at this screen
    /// point, as an obstacle no label may ignore.</summary>
    public static LabelBox BoxOf(in PlacedLabel label, ScreenPoint anchor)
    {
        double left = anchor.X + label.OffsetX, top = anchor.Y + label.OffsetY;
        return new LabelBox(left, top, left + label.Width, top + label.Height, NoOwner);
    }

    public static LabelBox Padded(in LabelBox box) =>
        new(box.Left - HalfGap, box.Top - HalfGap, box.Right + HalfGap, box.Bottom + HalfGap, box.Owner);

    /// <summary>Whether a box shares area with the viewport.</summary>
    public static bool Intersects(in LabelBox box, double width, double height) =>
        box.Right > 0 && box.Left < width && box.Bottom > 0 && box.Top < height;

    /// <summary>Whether a box lies wholly inside the viewport.</summary>
    public static bool Inside(in LabelBox box, double width, double height) =>
        box.Left >= 0 && box.Top >= 0 && box.Right <= width && box.Bottom <= height;
}
