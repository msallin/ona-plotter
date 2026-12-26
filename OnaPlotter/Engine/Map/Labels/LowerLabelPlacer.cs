namespace OnaPlotter.Engine.Map.Labels;

/// <summary>
/// Places the labels of one source in the room the labels of
/// <see cref="LabelPlacer"/> leave, and off the symbols those belong to. It
/// works after the placer, from what that has placed, and gives it nothing
/// back: with these labels or without, every other one is in the same place in
/// the same frame. Several of them have an order too, each around those above
/// it.
///
/// <para>It is a <see cref="LabelPass"/> of its own, at most every
/// <see cref="LabelPlacer.DefaultMinPassInterval"/> and for
/// <see cref="BudgetMs"/> of a frame, and none in a frame in which the placers
/// above have labels left to place. In between the labels ride on their
/// anchors.</para>
/// </summary>
internal sealed class LowerLabelPlacer : ILabelObstacles
{
    /// <summary>The most time of a frame, in ms.</summary>
    public const double BudgetMs = 2;

    // What a pass is made for; another value asks for another pass.
    private readonly record struct Input(long Camera, long Labels, long Above, long Around, long Source, long Sizes);

    private readonly MapCamera _camera;
    private readonly LabelPlacer _labels;
    private readonly LowerLabelPlacer? _above;
    private readonly IVersionedObstacles? _around;
    private readonly ILabelMetrics _metrics;
    private readonly TimeProvider _clock;
    private readonly long _budgetTicks;
    private readonly List<ILabelSource> _source;
    private readonly LabelPass _pass = new();
    private Input _input;
    private double _startedMs = double.NegativeInfinity;

    /// <param name="source">The labels to place. The symbol of each keeps the
    /// others off.</param>
    /// <param name="metrics">Their sizes.</param>
    /// <param name="above">Whose labels these go around too; its
    /// <see cref="Tick"/> comes before this one's.</param>
    /// <param name="around">Anything else these go around.</param>
    /// <param name="budgetClock">What the budget is measured on; the system
    /// clock when null.</param>
    public LowerLabelPlacer(MapCamera camera, LabelPlacer labels, ILabelSource source, ILabelMetrics metrics,
        LowerLabelPlacer? above = null, IVersionedObstacles? around = null, TimeProvider? budgetClock = null)
    {
        _camera = camera;
        _labels = labels;
        _above = above;
        _around = around;
        _metrics = metrics;
        _clock = budgetClock ?? TimeProvider.System;
        _budgetTicks = Math.Max(1, (long)(BudgetMs * _clock.TimestampFrequency / 1000));
        _source = [source];
    }

    /// <summary>The labels of the last finished pass.</summary>
    public ReadOnlySpan<PlacedLabel> Placed => _pass.Result;

    /// <summary>Changes whenever <see cref="Placed"/> does.</summary>
    public long Version { get; private set; }

    /// <summary>When it next has work, in frame time, as of the last
    /// <see cref="Tick"/>: 0 for in the next frame, null for none.</summary>
    public double? NextWorkMs { get; private set; }

    /// <summary>Places for this frame's share of time; true when
    /// <see cref="Placed"/> is another.</summary>
    public bool Tick(double t)
    {
        var now = InputNow;
        bool finished = false;
        // A label whose size was lost stays for one pass (LabelPass.HadPending).
        bool wanted = now != _input || _pass.HadPending;
        // Else the ones above need the time, and ask for the next frame themselves.
        if (_labels.DeferredCount == 0 && _above?.NextWorkMs is not 0)
        {
            if (!_pass.IsRunning && wanted && t >= DueMs)
            {
                _pass.Start(_camera, _source, _metrics, this);
                _startedMs = t;
                _input = now;
            }
            finished = _pass.IsRunning && _pass.Run(_clock, _clock.GetTimestamp() + _budgetTicks, _source);
            if (finished) Version++;
            wanted = now != _input || _pass.HadPending;
        }
        bool next = _pass.IsRunning || (wanted && DueMs <= t);
        NextWorkMs = next ? 0 : wanted ? DueMs : null;
        return finished;
    }

    /// <summary>There are no labels any more; the next ones are placed at
    /// once.</summary>
    public void Clear()
    {
        _pass.Clear();
        Version++;
        _startedMs = double.NegativeInfinity;
        _input = default;
        NextWorkMs = null;
    }

    private Input InputNow =>
        new(_camera.Version, _labels.Version, _above?.Version ?? 0, _around?.ObstacleVersion ?? 0, _source[0].LabelVersion, _metrics.MetricsVersion);

    private double DueMs => _startedMs + LabelPlacer.DefaultMinPassInterval.TotalMilliseconds;

    void ILabelObstacles.AddObstaclesTo(LabelGrid grid)
    {
        AddLabels(grid, _labels.Placed);
        for (int i = 0; i < _labels.SourceCount; i++) AddSymbols(grid, _labels.SourceAt(i), own: false);
        if (_above is not null) AddLabels(grid, _above.Placed);
        _around?.AddObstaclesTo(grid);
        AddSymbols(grid, _source[0], own: true);
    }

    private void AddLabels(LabelGrid grid, ReadOnlySpan<PlacedLabel> labels)
    {
        foreach (ref readonly var label in labels)
        {
            var at = _camera.WorldToScreen(label.Anchor);
            double left = at.X + label.OffsetX, top = at.Y + label.OffsetY;
            Add(grid, new LabelBox(left, top, left + label.Width, top + label.Height, LabelLayout.NoOwner));
        }
    }

    // The owner of a symbol is the place of its candidate, as the pass counts
    // them: a label may lie on its own.
    private void AddSymbols(LabelGrid grid, ILabelSource source, bool own)
    {
        var candidates = source.LabelCandidates;
        for (int i = 0; i < candidates.Length; i++)
        {
            ref readonly var c = ref candidates[i];
            if (c.SymbolSizePx <= 0) continue;
            var at = _camera.WorldToScreen(LabelLayout.DrawnAnchor(c.Anchor, c.AnchorIsPlaced, _camera));
            Add(grid, LabelLayout.Symbol(at, c.SymbolSizePx, own ? i : LabelLayout.NoOwner));
        }
    }

    private void Add(LabelGrid grid, in LabelBox box)
    {
        if (LabelLayout.Intersects(box, _camera.ViewportWidth, _camera.ViewportHeight)) grid.Add(LabelLayout.Padded(box));
    }
}
