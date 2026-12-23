namespace OnaPlotter.Engine;

/// <summary>
/// The fixed phases of an Engine A frame, in the order they run
/// (Appendix E 1 of the plan, <c>docs/engine/contract.md</c>). The host does
/// its own work at the start of a phase, then runs the stages registered for
/// it, in the order they were added.
/// <list type="number">
/// <item><see cref="Input"/>: the pointer records go to the gestures, then
/// the gesture tick (the camera moves and settles), then hover.</item>
/// <item><see cref="Layers"/>: the sprite atlas is rebuilt if stale, then
/// layers set and remove their batches for this frame's camera and data.</item>
/// <item><see cref="Glyphs"/>: the glyph atlas rasterises the (text, look)
/// pairs the layers asked for, so the placer measures them this frame.</item>
/// <item><see cref="Labels"/>: the label placer ticks over the label
/// sources, then the label layer writes what it placed.</item>
/// <item><see cref="Tiles"/>: rings and the active chart, then the tile
/// frame (requests, swaps, and the tile batches it rebuilds).</item>
/// <item><see cref="Upload"/>: the scene's changes go to the renderer.</item>
/// <item><see cref="Draw"/>: one draw, when anything changed.</item>
/// </list>
/// When adding a phase: insert it at its place here, run it from
/// <see cref="GlEngineHost"/>'s frame, and say whether stages may register
/// for it (<see cref="FrameStages.Accepts"/>).
/// </summary>
public enum FramePhase
{
    Input = 0,
    Layers = 1,
    Glyphs = 2,
    Labels = 3,
    Tiles = 4,
    Upload = 5,
    Draw = 6,
}

/// <summary>
/// One step a lane adds to the frame (a layer's update, the glyph atlas, a
/// label layer), registered on the host for a <see cref="FramePhase"/>
/// instead of editing the host. <see cref="Run"/> is called once per frame
/// with the frame time <c>t</c> (JS <c>performance.now()</c>, ms); it must
/// allocate nothing in steady state and must not add or remove stages.
/// </summary>
public interface IFrameStage
{
    void Run(double t);
}

/// <summary>
/// A part of the frame with work due at a later frame time and none
/// before it (a compaction an interval holds back), registered on the host
/// (<c>GlEngineHost.AddWakeSource</c>), which arms its wake for the earliest
/// such time once no frame follows, instead of running frames to wait.
/// </summary>
public interface IWakeSource
{
    /// <summary>The frame time work is due at; null with none. Read after
    /// every frame; must not allocate.</summary>
    double? NextWakeMs { get; }
}

/// <summary>
/// The stages registered per <see cref="FramePhase"/>, run in registration
/// order. Running a phase is an indexed loop over a list (no allocation, no
/// enumerator); registering or removing while a phase runs throws, so a
/// frame's order never depends on what a stage did in it.
/// </summary>
public sealed class FrameStages
{
    private readonly List<IFrameStage>[] _stages = new List<IFrameStage>[(int)FramePhase.Draw + 1];
    private bool _running;

    public FrameStages()
    {
        for (int i = 0; i < _stages.Length; i++) _stages[i] = [];
    }

    /// <summary>Whether stages may register for <paramref name="phase"/>:
    /// every phase but <see cref="FramePhase.Upload"/> and
    /// <see cref="FramePhase.Draw"/>, which are the host's alone (a stage
    /// after the upload would set data nothing sends this frame).</summary>
    public static bool Accepts(FramePhase phase) => phase is >= FramePhase.Input and <= FramePhase.Tiles;

    /// <summary>Stages registered for <paramref name="phase"/>.</summary>
    public int Count(FramePhase phase) => _stages[(int)phase].Count;

    /// <exception cref="ArgumentOutOfRangeException">A phase stages may
    /// not register for.</exception>
    /// <exception cref="InvalidOperationException">The stage is registered
    /// for the phase already, or a phase is running.</exception>
    public void Add(FramePhase phase, IFrameStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        if (!Accepts(phase)) throw new ArgumentOutOfRangeException(nameof(phase), phase, "the host alone runs this phase");
        ThrowIfRunning();
        var list = _stages[(int)phase];
        if (list.Contains(stage)) throw new InvalidOperationException($"the stage is registered for {phase} already");
        list.Add(stage);
    }

    /// <summary>Removes a stage; false when it was not registered.</summary>
    /// <exception cref="InvalidOperationException">A phase is running.</exception>
    public bool Remove(FramePhase phase, IFrameStage stage)
    {
        if (!Accepts(phase)) return false;
        ThrowIfRunning();
        return _stages[(int)phase].Remove(stage);
    }

    /// <summary>Runs the stages of <paramref name="phase"/> for frame time
    /// <paramref name="t"/>.</summary>
    public void Run(FramePhase phase, double t)
    {
        var list = _stages[(int)phase];
        if (list.Count == 0) return;
        _running = true;
        try
        {
            for (int i = 0; i < list.Count; i++) list[i].Run(t);
        }
        finally
        {
            _running = false;
        }
    }

    private void ThrowIfRunning()
    {
        if (_running) throw new InvalidOperationException("stages cannot be added or removed while a phase runs");
    }
}
