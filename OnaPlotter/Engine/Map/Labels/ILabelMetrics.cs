namespace OnaPlotter.Engine.Map.Labels;

/// <summary>
/// Font metrics of one <see cref="LabelLook"/>, in CSS px, for a box the
/// placer reserves before the text itself is measured.
/// </summary>
/// <param name="LineHeightPx">Height of one line, leading included.</param>
/// <param name="MaxAdvancePx">The widest advance of a glyph of the scripts
/// labels are written in (not an average), so an estimate is not narrower
/// than the text. A rare wider glyph (U+FDFD) can make it short until the
/// text is measured.</param>
/// <param name="PaddingXPx">Padding left and right of the text, each side.</param>
/// <param name="PaddingYPx">Padding above and below the text, each side.</param>
public readonly record struct LabelLookMetrics(float LineHeightPx, float MaxAdvancePx, float PaddingXPx, float PaddingYPx)
{
    /// <summary>
    /// A box no smaller than <paramref name="text"/> drawn in this look:
    /// the longest line's UTF-16 length times the widest advance, by the
    /// number of lines times the line height, plus padding.
    /// Example: "Freya\n0.12nm  T -9′" with line height 14, widest advance
    /// 9 and padding 4 x 2 is 13 * 9 + 8 = 125 wide (the 13-character
    /// second line) and 2 * 14 + 4 = 32 tall.
    /// </summary>
    public (float WidthPx, float HeightPx) Estimate(string text)
    {
        int lines = 1, longest = 0, run = 0;
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                lines++;
                run = 0;
                continue;
            }
            if (++run > longest) longest = run;
        }
        return (longest * MaxAdvancePx + 2 * PaddingXPx, lines * LineHeightPx + 2 * PaddingYPx);
    }
}

/// <summary>
/// How big a label is on screen, for <see cref="LabelPlacer"/>. Sources only
/// say what a label reads and how it looks (<see cref="LabelCandidate.Text"/>,
/// <see cref="LabelCandidate.Look"/>); the size comes from whoever rasterises
/// the text: the label atlas, which measures each distinct (text, look) pair
/// at the device pixel ratio and reports it in CSS px.
///
/// <para><b>What an implementer must do.</b></para>
/// <list type="number">
/// <item>Rasterise every new (text, look) pair of the frame synchronously,
/// before <see cref="LabelPlacer.Tick"/> runs in that frame, so a label is
/// measurable in the frame its source first offers it. "Freya" as a
/// <see cref="LabelLook.Name"/> pill and "Freya" as a chip title are two
/// entries.</item>
/// <item>Never let a Distress or Danger text go unmeasured: rasterise those
/// priorities first and, when the atlas is full, give up lower priorities'
/// entries instead. The placer still shows such a label it cannot measure,
/// at its last size or at <see cref="LookMetrics"/>' estimate, flagged
/// <see cref="PlacedLabel.IsPending"/>; a lower label the last pass showed
/// keeps its last size the same way for one more pass (an atlas measures
/// within the frame, so one still unmeasured after it was left out and
/// goes).</item>
/// <item>Draw a pending label (the renderer's part): the texture the same
/// (source, key) last had, in the box the placer gives, or, when there is
/// none, an empty pill of the look (its border and fill, no text), so the
/// helm sees that a label is there until the text arrives.</item>
/// <item>Bump <see cref="MetricsVersion"/> whenever any size may have changed:
/// new entries, a rebuild at a new device pixel ratio, a context restore.
/// The placer re-places on a new value.</item>
/// <item>Return sizes in CSS px (device px divided by the ratio), and
/// conservative <see cref="LookMetrics"/>.</item>
/// <item>Allocate nothing in <see cref="TryMeasure"/> and
/// <see cref="LookMetrics"/>: the placer calls them for every candidate in
/// every frame in which it places.</item>
/// </list>
/// </summary>
public interface ILabelMetrics
{
    /// <summary>Changes whenever any size may have changed (see the
    /// interface remarks).</summary>
    long MetricsVersion { get; }

    /// <summary>The box of <paramref name="text"/> drawn in
    /// <paramref name="look"/>, in CSS px, or false when the atlas has no
    /// entry for it (yet).</summary>
    bool TryMeasure(string text, LabelLook look, out float widthPx, out float heightPx);

    /// <summary>The look's font metrics, for the estimate of a box not
    /// measured yet.</summary>
    LabelLookMetrics LookMetrics(LabelLook look);
}
