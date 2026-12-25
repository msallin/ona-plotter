using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// Places the map's names in the room the labels of <see cref="LabelPlacer"/>
/// leave, and off the symbols those belong to. It works after the placer, from
/// what that has placed, and gives it nothing back: with names or without, every
/// other label is in the same place in the same frame.
///
/// <para>It is a <see cref="LabelPass"/> of its own, at most every
/// <see cref="LabelPlacer.DefaultMinPassInterval"/> and for
/// <see cref="BudgetMs"/> of a frame, and none in a frame in which the placer
/// has labels left to place. In between the names ride on their anchors, under
/// all labels and symbols (<see cref="SceneSlot.MapNames"/>).</para>
/// </summary>
internal sealed class MapNamePlacer : ILabelObstacles
{
    /// <summary>The most time of a frame, in ms.</summary>
    public const double BudgetMs = 2;

    // What a pass is made for; another value asks for another pass.
    private readonly record struct Input(long Camera, long Labels, long Names, long Sizes);

    private readonly MapCamera _camera;
    private readonly LabelPlacer _labels;
    private readonly ILabelMetrics _metrics;
    private readonly TimeProvider _clock;
    private readonly long _budgetTicks;
    private readonly List<ILabelSource> _source;
    private readonly LabelPass _pass = new();
    private Input _input;
    private double _startedMs = double.NegativeInfinity;

    /// <param name="names">The names to place.</param>
    /// <param name="metrics">Their sizes.</param>
    /// <param name="budgetClock">What the budget is measured on; the system
    /// clock when null.</param>
    public MapNamePlacer(MapCamera camera, LabelPlacer labels, ILabelSource names, ILabelMetrics metrics, TimeProvider? budgetClock = null)
    {
        _camera = camera;
        _labels = labels;
        _metrics = metrics;
        _clock = budgetClock ?? TimeProvider.System;
        _budgetTicks = Math.Max(1, (long)(BudgetMs * _clock.TimestampFrequency / 1000));
        _source = [names];
    }

    /// <summary>The names of the last finished pass.</summary>
    public ReadOnlySpan<PlacedLabel> Placed => _pass.Result;

    /// <summary>When it next has work, in frame time, as of the last
    /// <see cref="Tick"/>: 0 for in the next frame, null for none.</summary>
    public double? NextWorkMs { get; private set; }

    /// <summary>Places for this frame's share of time; true when
    /// <see cref="Placed"/> is another.</summary>
    public bool Tick(double t)
    {
        var now = new Input(_camera.Version, _labels.Version, _source[0].LabelVersion, _metrics.MetricsVersion);
        bool finished = false;
        // A name whose size was lost stays for one pass (LabelPass.HadPending).
        bool wanted = now != _input || _pass.HadPending;
        // Else the placer needs the time, and asks for the next frame itself.
        if (_labels.DeferredCount == 0)
        {
            if (!_pass.IsRunning && wanted && t >= DueMs)
            {
                _pass.Start(_camera, _source, _metrics, this);
                _startedMs = t;
                _input = now;
            }
            finished = _pass.IsRunning && _pass.Run(_clock, _clock.GetTimestamp() + _budgetTicks, _source);
            wanted = now != _input || _pass.HadPending;
        }
        bool next = _pass.IsRunning || (wanted && DueMs <= t);
        NextWorkMs = next ? 0 : wanted ? DueMs : null;
        return finished;
    }

    /// <summary>There are no names any more; the next ones are placed at
    /// once.</summary>
    public void Clear()
    {
        _pass.Start(_camera, [], _metrics, this);
        _pass.Run(_clock, long.MaxValue, _source);
        _startedMs = double.NegativeInfinity;
        _input = default;
        NextWorkMs = null;
    }

    private double DueMs => _startedMs + LabelPlacer.DefaultMinPassInterval.TotalMilliseconds;

    void ILabelObstacles.AddObstaclesTo(LabelGrid grid)
    {
        foreach (ref readonly var label in _labels.Placed)
        {
            var at = _camera.WorldToScreen(label.Anchor);
            double left = at.X + label.OffsetX, top = at.Y + label.OffsetY;
            Add(grid, new LabelBox(left, top, left + label.Width, top + label.Height, LabelLayout.NoOwner));
        }
        for (int i = 0; i < _labels.SourceCount; i++)
        {
            foreach (ref readonly var c in _labels.SourceAt(i).LabelCandidates)
            {
                if (c.SymbolSizePx <= 0) continue;
                var at = _camera.WorldToScreen(LabelLayout.DrawnAnchor(c.Anchor, c.AnchorIsPlaced, _camera));
                Add(grid, LabelLayout.Symbol(at, c.SymbolSizePx, LabelLayout.NoOwner));
            }
        }
    }

    private void Add(LabelGrid grid, in LabelBox box)
    {
        if (LabelLayout.Intersects(box, _camera.ViewportWidth, _camera.ViewportHeight)) grid.Add(LabelLayout.Padded(box));
    }
}
