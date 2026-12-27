using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The figures of the soundings, in a batch of their own under the marks, in
/// their slot (<see cref="SceneSlot.ChartMarks"/>). <see cref="S57Marks"/>
/// decides when they are written.
/// </summary>
internal sealed class S57Soundings(SceneBuffers scene)
{
    // Under the marks, whose order is 0.
    private const int Order = -1;

    private float[] _records = [];

    /// <summary>Their batch, or none.</summary>
    public BatchHandle Batch { get; private set; } = BatchHandle.None;

    /// <summary>Writes them. Nothing is drawn while the digits are not
    /// ready.</summary>
    public void Write(WorldPoint origin, ReadOnlySpan<ChosenSounding> soundings, DepthDigits digits, Unit unit, bool isLight, bool isNight)
    {
        if (Batch == BatchHandle.None) Batch = scene.Create(SceneSlot.ChartMarks, BatchKind.TexturedQuads);
        int n = 0;
        if (digits.IsReady)
        {
            Buffers.EnsureCapacityDiscarding(ref _records, soundings.Length * DepthDigits.MaxQuads * QuadRecord.Floats);
            bool lowers = unit.LowersTenths;
            foreach (ref readonly var sounding in soundings)
            {
                n += digits.Write(_records.AsSpan(n * QuadRecord.Floats), (float)(sounding.At.X - origin.X), (float)(sounding.At.Y - origin.Y),
                    unit.DepthFigure(sounding.DepthM), lowers, S57MarkLooks.SoundingInk(isLight, isNight));
            }
        }
        scene.SetOrRemove(Batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), Order);
    }

    public void Drop()
    {
        if (Batch == BatchHandle.None) return;
        scene.Destroy(Batch);
        Batch = BatchHandle.None;
    }
}
