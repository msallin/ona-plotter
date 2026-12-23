using OnaPlotter.Engine.Map.Geometry;
using static OnaPlotter.Engine.Map.Labels.LabelLayout;

namespace OnaPlotter.Engine.Map.Labels;

/// <summary>
/// The Danger stage of <see cref="LabelPlacer"/>: reserves every protected
/// symbol and places every never-dropped label (Distress, then Danger) for
/// the camera as it is now. It runs, unbudgeted, in every frame in which the
/// camera or the data changed, so these labels never lag the chart; its
/// obstacles (<see cref="AddObstaclesTo"/>, <see cref="BlocksLower"/>) are
/// what the budgeted <see cref="LabelPass"/> places around and what the
/// composition hides lower labels behind.
///
/// <para><b>The Danger rule.</b> In order: Distress before Danger, and within
/// each the labels it showed last time first (in their order then), then
/// source and source order.</para>
/// <list type="number">
/// <item><b>On screen?</b> A label counts while any of its label box, its
/// symbol or its anchor is in the viewport, so a target in CPA alarm near an
/// edge keeps its label even when the label would fall outside. Otherwise it
/// is left out (<see cref="OffscreenCount"/>).</item>
/// <item><b>Where it asked.</b> If its box is wholly in view and clear of
/// every obstacle but its own symbol, it stays there.</item>
/// <item><b>Where it was.</b> A label moved last frame tries the same offset
/// from its anchor first, so a label that had to move does not hop between
/// places while the chart pans, zooms or turns.</item>
/// <item><b>Moved.</b> Otherwise it is moved into the viewport and searched
/// in its column, within <see cref="MaxShiftPx"/> of there: the first clear
/// place straight down, else the first straight up, each ending in the
/// viewport. Moved, it no longer sits beside its symbol, so its own symbol
/// is an obstacle like any other. One ordered sweep over the column's
/// blocked stretches finds both.</item>
/// <item><b>Beside.</b> If its column has no room there, the columns beside
/// it, one label width plus the gap apart, nearest first and right before
/// left, up to <see cref="MaxSideColumns"/> each way within the viewport.</item>
/// <item><b>No room.</b> Otherwise its own place in the viewport, unless a
/// hard obstacle (a protected symbol or a Distress label) is there: then the
/// same search in its own column against the hard obstacles alone, so it may
/// lie over another Danger label but never over a MOB, a SART, its label or
/// the own boat. Failing that too, it stays at its own place. Two overlapping labels beat one the helm cannot see, and
/// a label far from its target names nothing. A label placed over another
/// is an obstacle for the lower labels only (<see cref="BlocksLower"/>), not
/// for the labels searched after it.</item>
/// </list>
/// <para>A label off its asked place carries a leader from its anchor to the
/// box's nearest point. Leaders keep the lower labels off (as thin
/// segments), not other Danger labels: a leader draws under the labels.</para>
///
/// <para><b>Cost.</b> Bounded whatever the crowd: a label searches at most
/// 1 + 2 * <see cref="MaxSideColumns"/> columns (and its own once more against
/// the symbols), each within <see cref="MaxShiftPx"/> of its start, in a
/// window that doubles from twice the label's height; a column found full is
/// remembered for the rest of the run; at most <see cref="MaxSearchesPerRun"/>
/// labels a run search, and the searching stops for the run once
/// <see cref="MaxScannedPerRun"/> blocked stretches have been swept. The rest
/// take step 6 at once (the hard obstacles are few: a sweep of them is
/// cheap). A real harbour has a handful of Danger labels and
/// never meets the caps; the bench's 400-label scenes are what they are for.</para>
///
/// <para><b>Unmeasured.</b> A text the metrics do not have keeps the size it
/// was last placed at for the same (source, key), or else the look's
/// estimate, and is flagged pending (<see cref="PendingCount"/>): a CPA chip
/// whose figures tick never blinks out while the atlas catches up.</para>
/// </summary>
internal sealed class DangerLabels
{
    /// <summary>Columns tried on each side of a label's own.</summary>
    public const int MaxSideColumns = 3;

    /// <summary>How far, up or down, a label is searched in a column: about
    /// fifteen lines of names, so a moved label stays near its target.</summary>
    public const double MaxShiftPx = 256;

    /// <summary>Labels a run searches a place for; the rest stay at their own
    /// place (overlapping), so a pathological crowd costs a bounded frame.</summary>
    public const int MaxSearchesPerRun = 64;

    /// <summary>Blocked stretches a run sweeps before it stops searching:
    /// the work itself, capped, since one search in a dense crowd costs many
    /// times one in open water.</summary>
    public const int MaxScannedPerRun = 4000;

    // Columns remembered as full per run; when more are full the oldest
    // entry is forgotten (a slower search, never a wrong one).
    private const int FullColumnMemo = 32;

    // Hard obstacles, nothing is placed over them while the budget lasts:
    // protected symbols, and apart the Distress ones (Distress symbols and
    // labels), which nothing is placed over ever. Labels placed clear of
    // everything. Labels placed over another (the lower stage keeps off
    // them, the searches do not look at them). Leaders.
    private readonly LabelGrid _distress = new();
    private readonly LabelGrid _symbols = new();
    private readonly LabelGrid _labels = new();
    private readonly LabelGrid _overflow = new();
    private readonly LabelGrid _leaders = new();
    private LabelBox _lastSymbol;
    private LabelBox _lastDistressSymbol;
    private BlockedInterval[] _blocked = [];
    private Work[] _work = [];
    private int[] _order = [];
    // Sort keys of the labels shown last run: their place in it.
    private int[] _ranks = [];
    private int _count;
    private PlacedLabel[] _placed = [];
    private int _placedCount;
    private int _searches;
    private int _scanned;

    // Last placed size per label, for one the metrics lose.
    private Dictionary<(ILabelSource, long), (float W, float H)> _sizes = [];
    private Dictionary<(ILabelSource, long), (float W, float H)> _nextSizes = [];
    // Where each label was in the previous run's placement order (they are
    // placed first, in that order, so a stack keeps its order).
    private Dictionary<(ILabelSource, long), int> _shown = [];
    private Dictionary<(ILabelSource, long), int> _nextShown = [];
    // The offset from its anchor of each label placed off its asked place
    // in the previous run, tried first this run.
    private Dictionary<(ILabelSource, long), (float X, float Y)> _offsets = [];
    private Dictionary<(ILabelSource, long), (float X, float Y)> _nextOffsets = [];
    // Every key the previous run saw (to tell a new one).
    private HashSet<(ILabelSource, long)> _keys = [];
    private HashSet<(ILabelSource, long)> _nextKeys = [];
    // Ordinal of each reserved symbol's candidate, by (source, key), so a
    // lower label from an earlier pass can leave its own symbol out.
    private readonly Dictionary<(ILabelSource, long), int> _symbolOwners = [];

    private readonly (double Left, double Right, double From, double Height)[] _fullColumns = new (double, double, double, double)[FullColumnMemo];
    private int _fullColumnCount;
    private int _fullColumnNext;

    private double _width;
    private double _height;

    /// <summary>The labels of the last run, in placement order.</summary>
    public ReadOnlySpan<PlacedLabel> Placed => _placed.AsSpan(0, _placedCount);

    /// <summary>Labels the last run left out: label, symbol and anchor all
    /// outside the viewport.</summary>
    public int OffscreenCount { get; private set; }

    /// <summary>Labels the last run placed at a reused or estimated size
    /// because the metrics had none.</summary>
    public int PendingCount { get; private set; }

    /// <summary>Candidates in the sources' Danger prefixes the last run
    /// skipped as invalid.</summary>
    public int InvalidCount { get; private set; }

    /// <summary>Whether the last run saw a key the run before did not.</summary>
    public bool SawNewKey { get; private set; }

    /// <summary>The ordinal of the protected symbol a candidate reserved
    /// in the last run, or <see cref="LabelLayout.NoOwner"/>.</summary>
    public int SymbolOwnerOf(ILabelSource source, long key) =>
        _symbolOwners.TryGetValue((source, key), out int owner) ? owner : NoOwner;

    /// <summary>Whether the last run placed a label under this key.</summary>
    public bool HasPlaced(ILabelSource source, long key) => _shown.ContainsKey((source, key));

    /// <summary>Adds every obstacle of the last run (symbols, labels, labels
    /// placed over others, leaders) to a lower stage's grid.</summary>
    public void AddObstaclesTo(LabelGrid grid)
    {
        foreach (ref readonly var o in _distress.Obstacles) grid.Add(o);
        foreach (ref readonly var o in _symbols.Obstacles) grid.Add(o);
        foreach (ref readonly var o in _labels.Obstacles) grid.Add(o);
        foreach (ref readonly var o in _overflow.Obstacles) grid.Add(o);
        foreach (ref readonly var o in _leaders.Obstacles) grid.Add(o);
    }

    /// <summary>Whether a lower label's padded box collides with anything of
    /// the last run, leaving out the symbol of <paramref name="ignoreOwner"/>.</summary>
    public bool BlocksLower(in LabelBox padded, int ignoreOwner) =>
        _distress.Overlaps(padded, ignoreOwner) || _symbols.Overlaps(padded, ignoreOwner) || _labels.Overlaps(padded, ignoreOwner)
        || _overflow.Overlaps(padded, ignoreOwner) || _leaders.Overlaps(padded, ignoreOwner);

    /// <summary>
    /// Reads every source, reserves the protected symbols and places the
    /// never-dropped labels for <paramref name="camera"/> as it is now.
    /// Candidates are numbered in reading order across all sources (invalid
    /// ones included), the ordinal <see cref="LabelPass"/> uses too.
    /// </summary>
    public void Run(MapCamera camera, List<ILabelSource> sources, ILabelMetrics metrics)
    {
        _count = 0;
        _placed.AsSpan(0, _placedCount).Clear();
        _placedCount = 0;
        OffscreenCount = 0;
        PendingCount = 0;
        InvalidCount = 0;
        _symbolOwners.Clear();
        _nextSizes.Clear();
        _nextShown.Clear();
        _nextOffsets.Clear();
        _nextKeys.Clear();
        _fullColumnCount = 0;
        _fullColumnNext = 0;
        _searches = 0;
        _scanned = 0;
        _width = camera.ViewportWidth;
        _height = camera.ViewportHeight;
        _distress.Reset(_width, _height);
        _symbols.Reset(_width, _height);
        _labels.Reset(_width, _height);
        _overflow.Reset(_width, _height);
        _leaders.Reset(_width, _height);
        _lastSymbol = _lastDistressSymbol = default;
        if (camera.IsVisible)
        {
            Gather(camera, sources);
            Sort();
            for (int i = 0; i < _count; i++) Place(_order[i], metrics);
        }
        SawNewKey = false;
        foreach (var key in _nextKeys)
        {
            if (!_keys.Contains(key))
            {
                SawNewKey = true;
                break;
            }
        }
        _work.AsSpan(0, _count).Clear();
        (_sizes, _nextSizes) = (_nextSizes, _sizes);
        (_shown, _nextShown) = (_nextShown, _shown);
        (_offsets, _nextOffsets) = (_nextOffsets, _offsets);
        (_keys, _nextKeys) = (_nextKeys, _keys);
    }

    // Reads each source's Danger prefix only (ILabelSource.DangerCount):
    // the rest holds no candidate this stage places or reserves. Ordinals
    // still count every candidate, so they match LabelPass's.
    private void Gather(MapCamera camera, List<ILabelSource> sources)
    {
        int first = 0;
        for (int s = 0; s < sources.Count; s++)
        {
            var source = sources[s];
            var all = source.LabelCandidates;
            var candidates = all[..LabelLayout.DangerPrefix(source, all.Length)];
            int ordinal = first;
            first += all.Length;
            for (int i = 0; i < candidates.Length; i++, ordinal++)
            {
                ref readonly var c = ref candidates[i];
                if (!IsValid(c))
                {
                    InvalidCount++;
                    continue;
                }
                bool neverDropped = c.Priority.IsNeverDropped();
                bool protects = c.SymbolSizePx > 0 && c.Priority.ProtectsSymbol();
                if (!neverDropped && !protects) continue;
                var anchor = LabelLayout.DrawnAnchor(c.Anchor, c.AnchorIsPlaced, camera);
                var screen = camera.WorldToScreen(anchor);
                if (protects)
                {
                    var symbol = Symbol(screen, c.SymbolSizePx, ordinal);
                    if (Intersects(symbol, _width, _height))
                    {
                        if (c.Priority == LabelPriority.Distress) ReserveSymbol(_distress, symbol, ref _lastDistressSymbol);
                        else ReserveSymbol(_symbols, symbol, ref _lastSymbol);
                    }
                    _symbolOwners[(source, c.Key)] = ordinal;
                }
                if (!neverDropped || IsSymbolOnly(c)) continue;
                _nextKeys.Add((source, c.Key));
                if (_count == _work.Length)
                {
                    int size = Math.Max(16, _work.Length * 2);
                    Array.Resize(ref _work, size);
                    Array.Resize(ref _order, size);
                    Array.Resize(ref _ranks, size);
                }
                int rank = _shown.TryGetValue((source, c.Key), out int r) ? r : -1;
                _work[_count++] = new Work(c, source, ordinal, anchor, screen, rank);
            }
        }
    }

    // Distress before Danger; in each, the labels shown last time first, in
    // the order they were placed then (ranks are distinct, so the sort is
    // deterministic), then the others in reading order.
    private void Sort()
    {
        int n = 0;
        foreach (var priority in (ReadOnlySpan<LabelPriority>)[LabelPriority.Distress, LabelPriority.Danger])
        {
            int shownStart = n;
            for (int i = 0; i < _count; i++)
            {
                if (_work[i].Rank < 0 || _work[i].Candidate.Priority != priority) continue;
                _ranks[n] = _work[i].Rank;
                _order[n++] = i;
            }
            _ranks.AsSpan(shownStart, n - shownStart).Sort(_order.AsSpan(shownStart, n - shownStart));
            for (int i = 0; i < _count; i++)
            {
                if (_work[i].Rank < 0 && _work[i].Candidate.Priority == priority) _order[n++] = i;
            }
        }
    }

    private void Place(int index, ILabelMetrics metrics)
    {
        ref readonly var w = ref _work[index];
        ref readonly var c = ref w.Candidate;
        var key = (w.Source, c.Key);
        bool pending = !metrics.TryMeasure(c.Text, c.Look, out float width, out float height)
            || !float.IsFinite(width) || !float.IsFinite(height) || width <= 0 || height <= 0;
        if (pending)
        {
            (width, height) = _sizes.TryGetValue(key, out var last) ? last : metrics.LookMetrics(c.Look).Estimate(c.Text);
        }
        _nextSizes[key] = (width, height);

        var (dx, dy) = BoxOffset(c, width, height);
        double left = w.Screen.X + dx, top = w.Screen.Y + dy;
        var label = new LabelBox(left, top, left + width, top + height, w.Ordinal);
        if (!OnScreen(w, label))
        {
            OffscreenCount++;
            return;
        }
        if (pending) PendingCount++;
        var padded = Padded(label);
        LabelBox placed;
        bool overflow = false;
        if (Inside(label, _width, _height) && !_distress.Overlaps(padded, w.Ordinal)
            && !_symbols.Overlaps(padded, w.Ordinal) && !_labels.Overlaps(padded, w.Ordinal))
        {
            placed = padded;
        }
        else if (WhereItWas(w, key, width, height, out var kept))
        {
            placed = kept;
        }
        else
        {
            placed = Search(padded, out overflow);
        }
        (overflow ? _overflow : c.Priority == LabelPriority.Distress ? _distress : _labels).Add(placed);
        double rawLeft = placed.Left + HalfGap, rawTop = placed.Top + HalfGap;
        bool moved = placed.Left != padded.Left || placed.Top != padded.Top;
        if (moved)
        {
            double endX = Math.Clamp(w.Screen.X, rawLeft, rawLeft + width);
            double endY = Math.Clamp(w.Screen.Y, rawTop, rawTop + height);
            _leaders.Add(LabelBox.Segment(w.Screen.X, w.Screen.Y, endX, endY, w.Ordinal));
        }
        float offsetX = moved ? (float)(rawLeft - w.Screen.X) : dx;
        float offsetY = moved ? (float)(rawTop - w.Screen.Y) : dy;
        if (moved && !overflow) _nextOffsets[key] = (offsetX, offsetY);
        if (_placedCount == _placed.Length) Array.Resize(ref _placed, Math.Max(16, _placed.Length * 2));
        _placed[_placedCount++] = new PlacedLabel(w.Source, c.Key, c.Priority, c.Look, c.Text, w.Anchor,
            offsetX, offsetY, width, height, moved, pending) { AnchorIsPlaced = c.AnchorIsPlaced };
        _nextShown[key] = _placedCount - 1;
    }

    // Step 3: the offset the label had last run, if it still fits in view
    // and clear of every obstacle (its own symbol included: it is moved).
    private bool WhereItWas(in Work w, (ILabelSource, long) key, float width, float height, out LabelBox kept)
    {
        kept = default;
        if (!_offsets.TryGetValue(key, out var offset)) return false;
        double left = w.Screen.X + offset.X, top = w.Screen.Y + offset.Y;
        var raw = new LabelBox(left, top, left + width, top + height, w.Ordinal);
        if (!Inside(raw, _width, _height)) return false;
        kept = Padded(raw);
        return !_distress.Overlaps(kept, NoOwner) && !_symbols.Overlaps(kept, NoOwner) && !_labels.Overlaps(kept, NoOwner);
    }

    // A symbol exactly on the one reserved last (targets on one spot, a
    // pile in one cell otherwise) is one obstacle: the same candidate's is
    // already there; another candidate's makes it shared, so neither label
    // may ignore it as its own (it also covers the other target).
    private static void ReserveSymbol(LabelGrid grid, in LabelBox symbol, ref LabelBox last)
    {
        bool sameBox = grid.Count > 0 && symbol.Left == last.Left && symbol.Top == last.Top
            && symbol.Right == last.Right && symbol.Bottom == last.Bottom;
        if (!sameBox)
        {
            grid.Add(Padded(symbol));
        }
        else if (symbol.Owner != last.Owner)
        {
            grid.SetLastOwner(SharedOwner);
        }
        last = symbol;
    }

    // A label counts while its label, its symbol or its anchor is on screen.
    private bool OnScreen(in Work w, in LabelBox label)
    {
        if (Intersects(label, _width, _height)) return true;
        if (w.Screen.X >= 0 && w.Screen.X <= _width && w.Screen.Y >= 0 && w.Screen.Y <= _height) return true;
        return w.Candidate.SymbolSizePx > 0 && Intersects(Symbol(w.Screen, w.Candidate.SymbolSizePx, NoOwner), _width, _height);
    }

    // Steps 4 to 6 of the Danger rule, for a padded box; `overflow` when it
    // ends over another label.
    private LabelBox Search(in LabelBox padded, out bool overflow)
    {
        overflow = true;
        var start = IntoViewport(padded);
        if (_searches++ >= MaxSearchesPerRun || _scanned >= MaxScannedPerRun) return ClearOfHard(start);
        overflow = false;
        if (TryColumn(start, Against.All, out var placed)) return placed;
        double step = start.Right - start.Left;
        for (int k = 1; k <= MaxSideColumns; k++)
        {
            for (int side = 1; side >= -1; side -= 2)
            {
                double dx = side * k * step;
                var column = start with { Left = start.Left + dx, Right = start.Right + dx };
                if (column.Left + HalfGap < 0 || column.Right - HalfGap > _width) continue;
                if (TryColumn(column, Against.All, out placed)) return placed;
            }
        }
        overflow = true;
        return ClearOfHard(start);
    }

    // Step 6, and a label past the caps: its own place if no hard obstacle
    // is there, else the nearest place in its column clear of them (over
    // other labels), else its own place. Past the scan budget only the
    // Distress obstacles count: few, so cheap, and never covered.
    private LabelBox ClearOfHard(in LabelBox start)
    {
        var against = _scanned < MaxScannedPerRun ? Against.Hard : Against.Distress;
        bool blocked = _distress.Overlaps(start, NoOwner) || (against == Against.Hard && _symbols.Overlaps(start, NoOwner));
        if (!blocked) return start;
        return TryColumn(start, against, out var placed) ? placed : start;
    }

    // What a column search keeps clear of.
    private enum Against
    {
        // Every obstacle a search sees: hard ones and labels.
        All,
        // Protected symbols and Distress obstacles.
        Hard,
        // Distress symbols and labels only.
        Distress,
    }

    /// <summary>
    /// The first clear place in the column of <paramref name="start"/>
    /// straight down from it, else the first straight up, within
    /// <see cref="MaxShiftPx"/>, both with the label wholly in the viewport,
    /// clear of what <paramref name="against"/> names. A sweep over the column's blocked
    /// stretches, sorted by start, inside a window around the start: the
    /// free stretches between them are the places a box of this height fits.
    /// A place found inside the window is the nearest there is (any nearer
    /// one lies inside it too), so the window only doubles while the answer
    /// could lie beyond it.
    /// </summary>
    private bool TryColumn(in LabelBox start, Against against, out LabelBox placed)
    {
        placed = start;
        double height = start.Bottom - start.Top;
        double lo = -HalfGap, hi = _height + HalfGap, from = start.Top;
        if (against == Against.All && KnownFull(start.Left, start.Right, from, height)) return false;
        for (double reach = Math.Min(2 * height, MaxShiftPx); ; reach = Math.Min(2 * reach, MaxShiftPx))
        {
            double top = Math.Max(lo, from - reach), bottom = Math.Min(hi, from + height + reach);
            var blocked = Blocked(start.Left, start.Right, top, bottom, against);
            if (against != Against.Distress) _scanned += blocked.Length;
            double down = double.NaN, up = double.NaN;
            double cursor = top;
            foreach (var b in blocked)
            {
                if (b.Start > cursor) Consider(cursor, Math.Min(b.Start, bottom) - height, from, ref down, ref up);
                if (b.End > cursor) cursor = b.End;
                if (cursor >= bottom) break;
            }
            if (cursor < bottom) Consider(cursor, bottom - height, from, ref down, ref up);
            bool limitDown = bottom >= hi || reach >= MaxShiftPx, limitUp = top <= lo || reach >= MaxShiftPx;
            double found = !double.IsNaN(down) ? down : limitDown ? up : double.NaN;
            if (!double.IsNaN(found))
            {
                placed = start with { Top = found, Bottom = found + height };
                return true;
            }
            if (limitDown && limitUp)
            {
                if (against == Against.All) RememberFull(start.Left, start.Right, from, height);
                return false;
            }
        }
    }

    // The blocked stretches of a column window from the grids a search keeps
    // clear of, merged and sorted by start.
    private ReadOnlySpan<BlockedInterval> Blocked(double left, double right, double top, double bottom, Against against)
    {
        int n = Append(_distress, 0, left, right, top, bottom);
        if (against != Against.Distress) n = Append(_symbols, n, left, right, top, bottom);
        if (against == Against.All) n = Append(_labels, n, left, right, top, bottom);
        var all = _blocked.AsSpan(0, n);
        all.Sort();
        return all;
    }

    private int Append(LabelGrid grid, int n, double left, double right, double top, double bottom)
    {
        var part = grid.BlockedInColumn(left, right, top, bottom, NoOwner);
        if (_blocked.Length < n + part.Length) Array.Resize(ref _blocked, Math.Max(n + part.Length, _blocked.Length * 2));
        part.CopyTo(_blocked.AsSpan(n));
        return n + part.Length;
    }

    // A free stretch of tops [first, last]: the lowest top at or below
    // `from` if it is the first such stretch, the highest at or above it.
    private static void Consider(double first, double last, double from, ref double down, ref double up)
    {
        if (last < first) return;
        if (double.IsNaN(down) && last >= from) down = Math.Max(first, from);
        if (first <= from) up = Math.Min(last, from);
    }

    // A column with no room within reach of a start, for a height, has none
    // for a taller label from the same start for the rest of the run: the
    // obstacles only grow.
    private bool KnownFull(double left, double right, double from, double height)
    {
        for (int i = 0; i < _fullColumnCount; i++)
        {
            var (l, r, f, h) = _fullColumns[i];
            if (l == left && r == right && f == from && height >= h) return true;
        }
        return false;
    }

    private void RememberFull(double left, double right, double from, double height)
    {
        _fullColumns[_fullColumnNext] = (left, right, from, height);
        _fullColumnNext = (_fullColumnNext + 1) % FullColumnMemo;
        if (_fullColumnCount < FullColumnMemo) _fullColumnCount++;
    }

    // Moves a padded box so the label inside it lies in the viewport, its
    // left or top edge first when it is larger than the viewport (the
    // start of the text is what reads).
    private LabelBox IntoViewport(in LabelBox padded)
    {
        double dx = Shift(padded.Left + HalfGap, padded.Right - HalfGap, _width);
        double dy = Shift(padded.Top + HalfGap, padded.Bottom - HalfGap, _height);
        return dx == 0 && dy == 0 ? padded
            : new LabelBox(padded.Left + dx, padded.Top + dy, padded.Right + dx, padded.Bottom + dy, padded.Owner);

        static double Shift(double low, double high, double extent) =>
            low < 0 ? -low : high > extent ? Math.Max(extent - high, -low) : 0;
    }

    // A never-dropped candidate as the run reads it.
    private readonly struct Work(LabelCandidate candidate, ILabelSource source, int ordinal, WorldPoint anchor, ScreenPoint screen, int rank)
    {
        public readonly LabelCandidate Candidate = candidate;
        public readonly ILabelSource Source = source;
        public readonly int Ordinal = ordinal;
        public readonly WorldPoint Anchor = anchor;
        public readonly ScreenPoint Screen = screen;
        // Place in the previous run's order, or -1 when not shown then.
        public readonly int Rank = rank;
    }
}
