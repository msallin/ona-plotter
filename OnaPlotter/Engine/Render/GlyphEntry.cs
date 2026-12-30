using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// One (text, look) pair of <see cref="GlyphAtlas"/>: what it says, who asked
/// for it in the last scan of the sources, how big it is and, while it is
/// <see cref="Resident"/>, its slot in the texture. Pooled by the atlas.
/// </summary>
internal sealed class GlyphEntry
{
    public string Text = "";
    public LabelLook Look;
    public LabelPriority Priority;
    /// <summary>Its priority at the end of the scan before.</summary>
    public LabelPriority PriorityBefore;
    /// <summary>The scan that last saw a source offer it: the current one
    /// means live, an older one stale.</summary>
    public long LastSeen;
    /// <summary>Its place in the reading order of that scan.</summary>
    public long Sequence;
    /// <summary>The box in device px; 0 until measured.</summary>
    public int W, H;
    public int SlotX, SlotY, SlotW, SlotH;
    /// <summary>Holds a slot.</summary>
    public bool Resident;
    /// <summary>In this frame's batch of labels to place.</summary>
    public bool Queued;
    /// <summary>An empty pill, no label.</summary>
    public bool Pill;
    /// <summary>Tried without finding room, at
    /// <see cref="LeftOutPriority"/>: read again when a slot it fits goes
    /// stale or its priority rises.</summary>
    public bool LeftOut;
    public LabelPriority LeftOutPriority;
    /// <summary>Scans that measured it as nothing.</summary>
    public int EmptyMeasures;
    /// <summary>The last of them.</summary>
    public long EmptyMeasuredAt;
    /// <summary>Its place in the atlas's list.</summary>
    public int Index;
    /// <summary>Where it is in the texture, while resident.</summary>
    public AtlasRect Rect;

    public long SlotArea => (long)SlotW * SlotH;

    public bool Measured => W > 0 && H > 0;

    /// <summary>The slot its box needs, the clear padding included.</summary>
    public int NeededW => (W + 2 * GlyphAtlas.PaddingPx + GlyphAtlas.SlotQuantumPx - 1) / GlyphAtlas.SlotQuantumPx * GlyphAtlas.SlotQuantumPx;

    public int NeededH => H + 2 * GlyphAtlas.PaddingPx;

    public void LeaveOut()
    {
        LeftOut = true;
        LeftOutPriority = Priority;
    }
}
