using static OnaPlotter.Engine.Map.Labels.LabelLayout;

namespace OnaPlotter.Engine.Map.Labels;

/// <summary>
/// The budgeted pass of <see cref="LabelPlacer"/> over every label but
/// Danger (the lower labels have one of their own,
/// <see cref="LowerLabelPlacer"/>):
/// started for one camera, it reads and projects its candidates
/// once, starts from the Danger stage's obstacles for that camera (symbols,
/// Danger labels, leaders: <see cref="DangerLabels.AddObstaclesTo"/>), and
/// places greedily, most important first,
/// dropping every label that collides with anything kept, unless it has a place
/// aside (<see cref="LabelCandidate.AsideYPx"/>). It can run over
/// several frames (<see cref="Run"/> stops at the deadline), and where the
/// slices fall never changes the result.
///
/// <para><b>Order.</b> By priority; within one, the labels the last
/// completed pass kept first, so two colliding labels do not swap when a
/// source reorders; then source and source order. A counting sort over
/// (priority, kept), linear and stable.</para>
///
/// <para><b>Mark symbols.</b> The symbols of the aids to navigation
/// (<see cref="LabelPriorities.KeepsSymbolFromLower"/>) become obstacles when
/// the order reaches their priority: no name of theirs or below covers a
/// buoy, and no label above them moves or drops for one.</para>
///
/// <para><b>Name obstacles.</b> What the names alone go around
/// (<see cref="LabelLook.Name"/>) is in a grid of its own: in the one every
/// label asks, a hazard would take away a CPA warning chip, the next
/// waypoint's label or the figure of a measurement to it. A name with no room
/// clear of it is left out, also one the last pass kept.</para>
///
/// <para><b>Off screen.</b> A label is placed when its box shares area with
/// the viewport the pass started for. One so far outside that no box of its
/// text could reach it (<see cref="FarOutsidePx"/>) is counted off screen
/// before it is measured, so a chart full of names out of view costs the
/// pass a projection each.</para>
/// </summary>
internal sealed class LabelPass
{
    // Labels placed between two reads of the clock.
    internal const int ClockCheckInterval = 8;

    // How far outside the viewport an anchor must lie for its label to be
    // skipped unmeasured, on top of the label's offset and the widest its
    // text can be: room for the padding, the height, a glyph wider than the
    // look's widest advance, and a pending label's size from before a change
    // of the type size. Larger only measures more labels.
    internal const double FarOutsidePx = 256;

    private readonly LabelGrid _grid = new();
    // What the names alone go around.
    private readonly LabelGrid _offNames = new();
    private Work[] _work = [];
    private int[] _order = [];
    private int _count;
    private int _cursor;
    // Mark symbols on screen, until the order reaches their priority.
    private LabelBox[] _symbols = [];
    private int _symbolCount;
    // What the pass places its labels around: so many of the grid's first.
    private int _obstacles;
    private PlacedLabel[] _building = [];
    private int _buildingCount;
    private PlacedLabel[] _result = [];
    private int _resultCount;
    // The labels the last completed pass kept, with their sizes: kept
    // first, and an unmeasured one keeps its size (an atlas rebuild must not
    // blank the chart's names for a frame).
    private Dictionary<(ILabelSource, long), (float W, float H)> _kept = [];
    private double _width;
    private double _height;

    /// <summary>A pass has started and not finished.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Candidates the running pass has not decided yet.</summary>
    public int Deferred => IsRunning ? _count - _cursor : 0;

    /// <summary>The labels of the last completed pass, sources removed
    /// since filtered out, in placement order.</summary>
    public ReadOnlySpan<PlacedLabel> Result => _result.AsSpan(0, _resultCount);

    public int DroppedCount { get; private set; }

    /// <summary>Candidates past the sources' Danger prefixes the last
    /// completed pass skipped as invalid, or because they belong in the
    /// prefix (a Danger label or a protected symbol after it: a source bug,
    /// since the Danger stage never reads them).</summary>
    public int InvalidCount { get; private set; }
    public int OffscreenCount { get; private set; }

    /// <summary>Candidates the last completed pass left out for want of a
    /// size; one far outside the viewport is not measured and counts in
    /// <see cref="OffscreenCount"/>.</summary>
    public int UnmeasuredCount { get; private set; }

    /// <summary>Whether the last completed pass showed a label pending (at
    /// its last size): the next pass, which keeps no pending size, decides
    /// it from the metrics again.</summary>
    public bool HadPending { get; private set; }

    private int _dropped;
    private int _offscreen;
    private int _unmeasured;
    private int _invalid;

    /// <summary>Starts a pass for <paramref name="camera"/> as it is now, on
    /// top of <paramref name="obstacles"/>, the Danger stage's run for the same
    /// camera and data, reading candidates in the same order (the ordinals
    /// match). <paramref name="nameObstacles"/> are what the names alone go
    /// around, as it is now.</summary>
    public void Start(MapCamera camera, List<ILabelSource> sources, ILabelMetrics metrics, ILabelObstacles obstacles,
        ILabelObstacles? nameObstacles = null)
    {
        Abort();
        _width = camera.ViewportWidth;
        _height = camera.ViewportHeight;
        _dropped = _offscreen = _unmeasured = _invalid = 0;
        IsRunning = true;
        if (!camera.IsVisible) return;
        _grid.Reset(_width, _height);
        obstacles.AddObstaclesTo(_grid);
        _obstacles = _grid.Count;
        _offNames.Reset(_width, _height);
        nameObstacles?.AddObstaclesTo(_offNames);
        Gather(camera, sources, metrics);
        SortByPriority();
    }

    /// <summary>Throws the running pass away, if any.</summary>
    public void Abort()
    {
        _work.AsSpan(0, _count).Clear();
        _building.AsSpan(0, _buildingCount).Clear();
        _count = _cursor = _symbolCount = _buildingCount = 0;
        IsRunning = false;
    }

    /// <summary>Places labels until the pass is done or, after at least
    /// <see cref="ClockCheckInterval"/> of them, the clock passes
    /// <paramref name="deadline"/>. Returns true when the pass completed;
    /// its labels are then <see cref="Result"/>.</summary>
    public bool Run(TimeProvider clock, long deadline, List<ILabelSource> sources)
    {
        int sinceCheck = 0;
        while (_cursor < _count)
        {
            Place(_order[_cursor++]);
            if (++sinceCheck < ClockCheckInterval) continue;
            sinceCheck = 0;
            if (_cursor < _count && clock.GetTimestamp() >= deadline) return false;
        }
        Complete(sources);
        return true;
    }

    private void Gather(MapCamera camera, List<ILabelSource> sources, ILabelMetrics metrics)
    {
        int ordinal = 0;
        for (int s = 0; s < sources.Count; s++)
        {
            var source = sources[s];
            var candidates = source.LabelCandidates;
            int prefix = DangerPrefix(source, candidates.Length);
            EnsureWorkCapacity(_count + candidates.Length);
            for (int i = 0; i < candidates.Length; i++, ordinal++)
            {
                ref readonly var c = ref candidates[i];
                if (!IsValid(c) || (i >= prefix && IsDangerStage(c)))
                {
                    // The prefix's invalid ones are the Danger stage's count.
                    if (i >= prefix) _invalid++;
                    continue;
                }
                if (c.Priority.IsNeverDropped()) continue;
                bool keepsSymbol = c.SymbolSizePx > 0 && c.Priority.KeepsSymbolFromLower();
                if (IsSymbolOnly(c) && !keepsSymbol) continue;
                var anchor = LabelLayout.DrawnAnchor(c.Anchor, c.AnchorIsPlaced, camera);
                var screen = camera.WorldToScreen(anchor);
                if (keepsSymbol) KeepSymbol(Symbol(screen, c.SymbolSizePx, ordinal));
                if (IsSymbolOnly(c)) continue;
                if (IsFarOutside(screen, c, metrics))
                {
                    _offscreen++;
                    continue;
                }
                bool kept = _kept.TryGetValue((source, c.Key), out var keptSize);
                bool pending = !TryMeasure(metrics, c, out float width, out float height);
                if (pending)
                {
                    if (!kept)
                    {
                        _unmeasured++;
                        continue;
                    }
                    (width, height) = keptSize;
                }
                var (left, top) = BoxOffset(c, width, height);
                _work[_count++] = new Work(c, source, ordinal, anchor, screen.X, screen.Y, left, top, width, height, kept, pending);
            }
        }
    }

    // Whether the label cannot reach the viewport, whatever it measures: a
    // long name far left of the view may still end inside it, so the bound
    // grows with the text. The one label skipped that Place could show is one
    // shown last pass whose text is now much shorter and not measured yet:
    // Place would stand it in at the size of the longer text.
    private bool IsFarOutside(ScreenPoint anchor, in LabelCandidate c, ILabelMetrics metrics)
    {
        double outside = Math.Max(
            Math.Max(-anchor.X, anchor.X - _width),
            Math.Max(-anchor.Y, anchor.Y - _height));
        if (outside <= FarOutsidePx) return false;
        double offset = Math.Max(Math.Abs(c.OffsetXPx), Math.Abs(c.OffsetYPx));
        double widest = c.Text.Length * metrics.LookMetrics(c.Look).MaxAdvancePx;
        return outside > FarOutsidePx + offset + widest;
    }

    private void KeepSymbol(in LabelBox symbol)
    {
        if (!Intersects(symbol, _width, _height)) return;
        if (_symbolCount == _symbols.Length) Array.Resize(ref _symbols, Math.Max(16, _symbols.Length * 2));
        _symbols[_symbolCount++] = Padded(symbol);
    }

    // Stable counting sort over (priority, kept), highest first.
    private void SortByPriority()
    {
        Span<int> next = stackalloc int[LabelPriorities.Count * 2];
        next.Clear();
        for (int i = 0; i < _count; i++) next[Bucket(_work[i])]++;
        int position = 0;
        for (int b = next.Length - 1; b >= 0; b--)
        {
            int n = next[b];
            next[b] = position;
            position += n;
        }
        for (int i = 0; i < _count; i++) _order[next[Bucket(_work[i])]++] = i;
    }

    private static int Bucket(in Work w) => (int)w.Candidate.Priority * 2 + (w.Kept ? 1 : 0);

    private void Place(int index)
    {
        ref readonly var w = ref _work[index];
        if (_symbolCount > 0 && w.Candidate.Priority <= LabelPriorities.HighestKeptOffMarks)
        {
            for (int i = 0; i < _symbolCount; i++) _grid.Add(_symbols[i]);
            _symbolCount = 0;
        }
        float aside = 0;
        var label = BoxOf(w, aside);
        if (!Intersects(label, _width, _height))
        {
            _offscreen++;
            return;
        }
        var padded = Padded(label);
        if ((w.Candidate.Look == LabelLook.Name && _offNames.Overlaps(padded, w.Ordinal))
            || (_grid.Overlaps(padded, w.Ordinal) && !HasRoomAside(w, ref padded, out aside)))
        {
            _dropped++;
            return;
        }
        _grid.Add(padded);
        if (_buildingCount == _building.Length) Array.Resize(ref _building, Math.Max(16, _building.Length * 2));
        ref readonly var c = ref w.Candidate;
        _building[_buildingCount++] = new PlacedLabel(w.Source, c.Key, c.Priority, c.Look, c.Text, w.Anchor,
            w.Left, w.Top + aside, w.Width, w.Height, HasLeader: false, IsPending: w.Pending) { AnchorIsPlaced = c.AnchorIsPlaced };
    }

    // The label's other places (LabelCandidate.AsideYPx), up before down, when
    // what the pass goes around has its own: two labels of the pass at one place
    // are not stacked.
    private bool HasRoomAside(in Work w, ref LabelBox padded, out float aside)
    {
        aside = -w.Candidate.AsideYPx;
        if (aside == 0 || !_grid.Overlaps(padded, w.Ordinal, ofFirst: _obstacles)) return false;
        padded = Padded(BoxOf(w, aside));
        if (!_grid.Overlaps(padded, w.Ordinal)) return true;
        aside = -aside;
        padded = Padded(BoxOf(w, aside));
        return !_grid.Overlaps(padded, w.Ordinal);
    }

    private static LabelBox BoxOf(in Work w, float aside)
    {
        double left = w.ScreenX + w.Left, top = w.ScreenY + w.Top + aside;
        return new LabelBox(left, top, left + w.Width, top + w.Height, w.Ordinal);
    }

    /// <summary>Forgets the running pass and the labels of the last.</summary>
    public void Clear()
    {
        Abort();
        _result.AsSpan(0, _resultCount).Clear();
        _resultCount = 0;
        _kept.Clear();
        HadPending = false;
    }

    // Swaps the finished pass in as the result, leaving out the labels of
    // sources removed while it ran, and lets go of what the pass held.
    private void Complete(List<ILabelSource> sources)
    {
        _result.AsSpan(0, _resultCount).Clear();
        (_result, _building) = (_building, _result);
        int n = 0;
        for (int i = 0; i < _buildingCount; i++)
        {
            if (sources.Contains(_result[i].Source)) _result[n++] = _result[i];
        }
        _result.AsSpan(n, _buildingCount - n).Clear();
        _resultCount = n;
        _buildingCount = 0;
        _work.AsSpan(0, _count).Clear();
        _count = _cursor = _symbolCount = 0;
        IsRunning = false;
        DroppedCount = _dropped;
        OffscreenCount = _offscreen;
        UnmeasuredCount = _unmeasured;
        InvalidCount = _invalid;
        // A label shown pending keeps its size for one pass, not for ever: an
        // atlas rebuild measures in the frame it happens in, so a label still
        // unmeasured a pass later was left out of the atlas and goes.
        _kept.Clear();
        HadPending = false;
        foreach (ref readonly var p in Result)
        {
            if (p.IsPending) HadPending = true;
            else _kept[(p.Source, p.Key)] = (p.Width, p.Height);
        }
    }

    private void EnsureWorkCapacity(int needed)
    {
        if (needed <= _work.Length) return;
        int size = Math.Max(Math.Max(16, _work.Length * 2), needed);
        Array.Resize(ref _work, size);
        Array.Resize(ref _order, size);
    }

    // A candidate as the pass reads it. Fields rather than properties so
    // the hot loop reads them by reference.
    private readonly struct Work(LabelCandidate candidate, ILabelSource source, int ordinal, WorldPoint anchor,
        double screenX, double screenY, float left, float top, float width, float height, bool kept, bool pending)
    {
        public readonly LabelCandidate Candidate = candidate;
        public readonly ILabelSource Source = source;
        public readonly int Ordinal = ordinal;
        public readonly WorldPoint Anchor = anchor;
        public readonly double ScreenX = screenX;
        public readonly double ScreenY = screenY;
        public readonly float Left = left;
        public readonly float Top = top;
        public readonly float Width = width;
        public readonly float Height = height;
        public readonly bool Kept = kept;
        public readonly bool Pending = pending;
    }
}
