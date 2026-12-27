namespace OnaPlotter.Engine.Map;

/// <summary>What a hit landed on. Numbered so geometry drawn over other
/// geometry ranks higher: an icon over a line over a fill.</summary>
public enum HitKind : byte
{
    /// <summary>Nothing was hit.</summary>
    None = 0,
    /// <summary>The inside of a filled polygon.</summary>
    Fill = 1,
    /// <summary>A polyline, within its touch tolerance.</summary>
    Line = 2,
    /// <summary>An icon's sprite rect, padded to the minimum target.</summary>
    Icon = 3,
}

/// <summary>
/// A feature as the scene draws it: the batch it is in and its place in
/// that batch. Together these are the feature's draw order
/// (<see cref="SceneBuffers"/> draws by slot, then <see cref="SceneBatch.Order"/>,
/// then handle, and a batch's records in sequence), which is what breaks a tie
/// between two hits: the one drawn on top wins.
/// </summary>
/// <param name="Slot">The slot of the feature's batch.</param>
/// <param name="Order">The batch's <see cref="SceneBatch.Order"/>.</param>
/// <param name="Batch">The batch; also how the caller tells which layer
/// the hit belongs to. For a <see cref="ChunkedBatch"/> its
/// <see cref="ChunkedBatch.Handle"/>: its chunks are one feature, so their
/// order never decides between two.</param>
/// <param name="Key">The feature within the batch, a key the layer maps
/// back to its feature (a record index, a label key); among equals the
/// higher key is taken as drawn later, on top.</param>
public readonly record struct HitTarget(SceneSlot Slot, int Order, BatchHandle Batch, long Key);

/// <summary>
/// Where an icon's sprite is drawn, in CSS pixels in screen axes: a
/// <see cref="Width"/> by <see cref="Height"/> rect centred
/// (<see cref="CenterX"/>, <see cref="CenterY"/>) from its anchor's screen
/// point. The layer fills it from the sprite it draws (its CSS size and
/// the quad's offsets), so the hit test needs nothing of the atlas.
/// </summary>
public readonly record struct IconRect(float CenterX, float CenterY, float Width, float Height)
{
    /// <summary>A sprite of the given size centred on its anchor.</summary>
    public static IconRect Centered(float width, float height) => new(0, 0, width, height);
}

/// <summary>
/// The outcome of a <see cref="HitTester"/> query.
/// </summary>
/// <param name="Kind">What was hit; <see cref="HitKind.None"/> for a miss.</param>
/// <param name="Target">The feature hit.</param>
/// <param name="DistancePx">CSS pixels from the touch to the drawn
/// geometry: 0 on the sprite, on the stroke or inside the fill, more when
/// only the touch tolerance reached it.</param>
/// <param name="Segment">For a line, the index of the nearest segment
/// (points <c>Segment</c> and <c>Segment + 1</c>), the one an edit inserts
/// into; -1 for a single-point line and for icons and fills.</param>
public readonly record struct HitResult(HitKind Kind, HitTarget Target, double DistancePx, int Segment)
{
    /// <summary>The result of a query that hit nothing.</summary>
    public static HitResult Miss => default;

    public bool IsHit => Kind != HitKind.None;

    /// <summary>
    /// Whether this hit wins over <paramref name="other"/>. A total order,
    /// so the winner of a query never depends on the order the layers
    /// test in:
    /// <list type="number">
    /// <item>any hit beats a miss;</item>
    /// <item>a line or an icon beats a fill, whatever their slots: an area
    /// covers much of the chart, and would take every tap on the symbols and
    /// lines inside it;</item>
    /// <item>the higher <see cref="SceneSlot"/> wins: what is drawn above
    /// is what the finger meets;</item>
    /// <item>in one slot, the smaller <see cref="DistancePx"/> wins, so a
    /// touch squarely on one vessel is not taken by the padded target of a
    /// neighbour drawn over it;</item>
    /// <item>at equal distance (two touches on drawn geometry), the feature
    /// drawn on top wins: higher batch order, then the later batch
    /// (handle), then the higher key;</item>
    /// <item>for one feature tested twice, the higher <see cref="HitKind"/>,
    /// then the lower segment.</item>
    /// </list>
    /// </summary>
    public bool Beats(in HitResult other)
    {
        if (!IsHit) return false;
        if (!other.IsHit) return true;
        if ((Kind == HitKind.Fill) != (other.Kind == HitKind.Fill)) return other.Kind == HitKind.Fill;
        if (Target.Slot != other.Target.Slot) return Target.Slot > other.Target.Slot;
        if (DistancePx != other.DistancePx) return DistancePx < other.DistancePx;
        if (Target.Order != other.Target.Order) return Target.Order > other.Target.Order;
        if (Target.Batch != other.Target.Batch) return Target.Batch.Value > other.Target.Batch.Value;
        if (Target.Key != other.Target.Key) return Target.Key > other.Target.Key;
        if (Kind != other.Kind) return Kind > other.Kind;
        return Segment < other.Segment;
    }
}
