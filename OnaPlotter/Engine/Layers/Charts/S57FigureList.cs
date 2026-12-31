using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>A sounding to draw, at its world point as
/// <see cref="ChosenMark"/>'s.</summary>
internal readonly record struct ChosenSounding(WorldPoint At, float DepthM);

/// <summary>
/// Chooses the figures of depths that are drawn: the soundings of the electronic
/// charts, and which of the chosen marks show a depth.
///
/// <para><b>Shallowest first</b>, soundings and hazards alike: a figure is left
/// out for one that is as shallow or shallower and nearer than
/// <see cref="SpacingPx"/>. A hazard without its figure keeps its symbol. Among
/// equals a hash of the place decides, so that figures do not move when a tile
/// comes.</para>
///
/// <para><b>Whole or not at all.</b> A part of a figure reads as another depth,
/// so one that a drawing above it or another figure would meet is not shown. It
/// still counts for the distance: no deeper figure takes its place. Where a
/// hazard's symbol would hide a shallower sounding, the hazard's own ring shows
/// that sounding's figure, if there is room for it; the depth is kept for the
/// hazard whether there is room or not (<see cref="HiddenSounding"/>).</para>
///
/// <para><b>Steps.</b> Distances are those at the zoom rounded down to halves
/// (<see cref="StepOf"/>); within a step drawings only move apart, so a pan and
/// a zoom within it choose nothing again. A turn of up to
/// <see cref="TurnStepDeg"/> from the bearing chosen at is allowed for.</para>
///
/// <para><b>Covered.</b> A sounding of a coarser tile goes where a finer tile of
/// the chart has an area, which has its own, and under an opaque chart
/// (<see cref="TileCovers"/>): an old number must not stand on a finer
/// chart's shade.</para>
///
/// <para>Reuses its buffers: a choice of as many figures allocates nothing. Not
/// thread safe.</para>
/// </summary>
internal sealed class S57FigureList
{
    /// <summary>The least distance of two figures, CSS px at the step's
    /// zoom.</summary>
    public const double SpacingPx = 24;

    /// <summary>The turn after which the figures are chosen again.</summary>
    public const double TurnStepDeg = 3;

    // The cells the marks are sought in: more than a figure and a symbol reach.
    private const double ReachPx = 48;

    // A figure that may be drawn; Mark -1 for a sounding.
    private readonly record struct Candidate(WorldPoint At, float DepthM, int Mark);

    // What a shown figure and its ring cover; empty for one not shown.
    private readonly record struct Cover(PxBox Figure, PxBox Ring);

    private readonly TileCovers _covers = new();
    private readonly PlaceGrid _grid = new();
    private readonly PlaceGrid _marks = new();
    private Candidate[] _candidates = [];
    private Cover[] _shown = [];
    private ulong[] _keys = [];
    private int[] _order = [];
    private ChosenSounding[] _soundings = [];
    private float[] _figures = [];
    private float[] _hidden = [];
    private int _count, _soundingCount;
    private double _spacing, _scale, _cos, _sin, _slack;
    private Unit _unit = Unit.Meters;

    /// <summary>The soundings to draw.</summary>
    public ReadOnlySpan<ChosenSounding> Soundings => _soundings.AsSpan(0, _soundingCount);

    /// <summary>Whether mark <paramref name="mark"/> of those given to
    /// <see cref="Choose"/> shows a depth.</summary>
    public bool HasFigure(int mark) => !float.IsNaN(_figures[mark]);

    /// <summary>The depth it shows: its own, or that of a shallower sounding its
    /// symbol would hide.</summary>
    public float FigureDepth(int mark) => _figures[mark];

    /// <summary>The shallowest sounding the symbol of hazard
    /// <paramref name="mark"/> hides that is shallower than the hazard, any for
    /// one of unknown depth; NaN for none.</summary>
    public float HiddenSounding(int mark) => _hidden[mark];

    public static double StepOf(double zoom) => Math.Floor(zoom * 2) / 2;

    public void Choose(TileLayers layers, VectorTiles tiles, ReadOnlySpan<ChosenMark> marks, double step, Unit unit, double bearingDeg)
    {
        int most = marks.Length;
        foreach (var layer in layers.Layers)
        {
            if (layer.Style?.HasMarks != true) continue;
            foreach (var tile in layer.Tiles.Selection.Draw)
                most += tiles.FeaturesOf(new TileKey(layer.Tiles.Source, tile.Id)).Soundings.Length;
        }
        _count = _soundingCount = 0;
        Buffers.EnsureCapacityDiscarding(ref _figures, marks.Length);
        _figures.AsSpan(0, marks.Length).Fill(float.NaN);
        Buffers.EnsureCapacityDiscarding(ref _hidden, marks.Length);
        _hidden.AsSpan(0, marks.Length).Fill(float.NaN);
        if (most == 0) return;
        Buffers.EnsureCapacityDiscarding(ref _candidates, most);
        Buffers.EnsureCapacityDiscarding(ref _shown, most);
        Buffers.EnsureCapacityDiscarding(ref _keys, most);
        Buffers.EnsureCapacityDiscarding(ref _order, most);
        Buffers.EnsureCapacityDiscarding(ref _soundings, most);
        _unit = unit;
        _scale = MapCamera.TileSizePx * Math.Pow(2, step);
        _spacing = SpacingPx / _scale;
        (_sin, _cos) = Math.SinCos(bearingDeg * Math.PI / 180);
        // What a turn of a step moves a place in reach by.
        _slack = ReachPx * Math.Sin(TurnStepDeg * Math.PI / 180);
        _grid.Prepare(most, _spacing);
        _marks.Prepare(Math.Max(marks.Length, 1), ReachPx / _scale);
        for (int i = 0; i < marks.Length; i++) _marks.Add(i, marks[i].At);

        CollectSoundings(layers, tiles);
        // Before the thinning: a hidden one is told, whatever is shown near it.
        foreach (ref readonly var sounding in _candidates.AsSpan(0, _count)) NoteHidden(sounding, marks);
        for (int i = 0; i < marks.Length; i++)
            if (S57Symbols.ShowsDepth(marks[i].Symbol)) Add(marks[i].At, marks[i].DepthM, i);
        _keys.AsSpan(0, _count).Sort(_order.AsSpan(0, _count));
        for (int i = 0; i < _count; i++)
        {
            int index = _order[i];
            if (_candidates[index].Mark < 0) ChooseSounding(index, marks);
            else ChooseHazard(index, marks);
        }
    }

    private void CollectSoundings(TileLayers layers, VectorTiles tiles)
    {
        foreach (var layer in layers.Layers)
        {
            if (layer.Style?.HasMarks != true) continue;
            _covers.Of(layers, layer);
            foreach (var tile in layer.Tiles.Selection.Draw)
            {
                var soundings = tiles.FeaturesOf(new TileKey(layer.Tiles.Source, tile.Id)).Soundings;
                if (soundings.Length == 0) continue;
                _covers.Tile(tiles, tile);
                var origin = tile.Origin;
                double size = tile.Size;
                foreach (ref readonly var sounding in soundings.AsSpan())
                {
                    var at = new WorldPoint(origin.X + sounding.X * size, origin.Y + sounding.Y * size);
                    if (!_covers.Hides(layers, at)) Add(at, sounding.DepthM, -1);
                }
            }
        }
        _covers.Clear();
    }

    // Keeps the sounding for each hazard whose symbol meets its figure.
    private void NoteHidden(in Candidate sounding, ReadOnlySpan<ChosenMark> marks)
    {
        var (at, depth, _) = sounding;
        var figure = DepthDigits.Box(_unit.DepthFigure(depth), _unit.LowersTenths);
        long column = _marks.Cell(at.X), row = _marks.Cell(at.Y);
        for (long y = row - 1; y <= row + 1; y++)
        {
            for (long x = column - 1; x <= column + 1; x++)
            {
                for (int i = _marks.First(x, y); i >= 0; i = _marks.Next(i))
                {
                    var mark = marks[i];
                    // False for a hazard as shallow as the sounding, or shallower.
                    if (!mark.Symbol.IsHazard || depth >= mark.DepthM || depth >= _hidden[i]) continue;
                    if (Meets(figure, at, S57MarkLooks.HitBox(mark.Symbol.Shape), mark.At)) _hidden[i] = depth;
                }
            }
        }
    }

    // Keyed by depth, a hazard before a sounding of it, then by the place.
    private void Add(WorldPoint at, float depth, int mark)
    {
        ulong hash = (ulong)BitConverter.DoubleToInt64Bits(at.X) * 0x9E37_79B9_7F4A_7C15UL
            ^ (ulong)BitConverter.DoubleToInt64Bits(at.Y) * 0xC2B2_AE3D_27D4_EB4FUL;
        _keys[_count] = (ulong)DepthOrder.Of(depth) << 32 | (mark < 0 ? 1UL << 31 : 0) | hash >> 33;
        _order[_count] = _count;
        _shown[_count] = default;
        _candidates[_count++] = new Candidate(at, depth, mark);
    }

    // What is in the grid is as shallow as what comes, or shallower.
    private void ChooseSounding(int index, ReadOnlySpan<ChosenMark> marks)
    {
        var (at, depth, _) = _candidates[index];
        bool isNear = IsNear(at, out bool isNearShown, out _, out bool isTwice);
        if (isNearShown) return;
        // Shown or not, it keeps deeper figures off. One at the place of another
        // sounding adds nothing to that, and many there would each be looked at.
        if (!isTwice) _grid.Add(index, at);
        if (isNear) return;
        var figure = DepthDigits.Box(_unit.DepthFigure(depth), _unit.LowersTenths);
        // The marks all lie above the soundings.
        if (IsUnderAMark(figure, at, -1, marks) || MeetsAFigure(figure, default, at)) return;
        _shown[index] = new Cover(figure, default);
        _soundings[_soundingCount++] = new ChosenSounding(at, depth);
    }

    private void ChooseHazard(int index, ReadOnlySpan<ChosenMark> marks)
    {
        var (at, depth, mark) = _candidates[index];
        bool isNear = IsNear(at, out bool isNearShown, out int hidden, out _);
        if (isNearShown) return;
        // Shown or not, it keeps deeper figures off.
        _grid.Add(index, at);
        if (isNear)
        {
            // Only the figure of a sounding this symbol would hide moves here.
            var other = _candidates[hidden];
            var box = DepthDigits.Box(_unit.DepthFigure(other.DepthM), _unit.LowersTenths);
            if (other.Mark >= 0 || !Meets(S57MarkLooks.HitBox(marks[mark].Symbol.Shape), at, box, other.At)) return;
            depth = other.DepthM;
        }
        var written = _unit.DepthFigure(depth);
        bool lowers = _unit.LowersTenths;
        var figure = DepthDigits.Box(written, lowers);
        var ring = S57MarkLooks.RingBox(marks[mark].Symbol.Shape, S57MarkLooks.IsWide(DepthDigits.Width(written, lowers)));
        bool isWhole = !IsUnderAMark(figure, at, mark, marks) && !MeetsAFigure(figure, ring, at);
        if (isWhole)
        {
            _shown[index] = new Cover(figure, ring);
            _figures[mark] = depth;
        }
    }

    // Whether a candidate entered is nearer than the least distance, whether one
    // of them is shown, the shallowest of them, and whether a sounding is at the
    // place itself.
    private bool IsNear(WorldPoint at, out bool isShown, out int shallowest, out bool hasSoundingThere)
    {
        isShown = hasSoundingThere = false;
        shallowest = -1;
        long column = _grid.Cell(at.X), row = _grid.Cell(at.Y);
        double least = _spacing * _spacing;
        for (long y = row - 1; y <= row + 1; y++)
        {
            for (long x = column - 1; x <= column + 1; x++)
            {
                for (int i = _grid.First(x, y); i >= 0; i = _grid.Next(i))
                {
                    var other = _candidates[i];
                    double dx = other.At.X - at.X, dy = other.At.Y - at.Y;
                    if (dx * dx + dy * dy >= least) continue;
                    isShown |= !_shown[i].Figure.IsEmpty;
                    hasSoundingThere |= other.Mark < 0 && other.At == at;
                    if (shallowest < 0 || other.DepthM < _candidates[shallowest].DepthM) shallowest = i;
                }
            }
        }
        return shallowest >= 0;
    }

    // Whether the figure or the ring of a new one and of a shown one meet. A
    // ring reaches past the least distance.
    private bool MeetsAFigure(in PxBox figure, in PxBox ring, WorldPoint at)
    {
        long column = _grid.Cell(at.X), row = _grid.Cell(at.Y);
        for (long y = row - 2; y <= row + 2; y++)
        {
            for (long x = column - 2; x <= column + 2; x++)
            {
                for (int i = _grid.First(x, y); i >= 0; i = _grid.Next(i))
                {
                    ref readonly var other = ref _shown[i];
                    if (other.Figure.IsEmpty) continue;
                    var there = _candidates[i].At;
                    if (Meets(figure, at, other.Figure, there) || Meets(figure, at, other.Ring, there) || Meets(ring, at, other.Figure, there))
                        return true;
                }
            }
        }
        return false;
    }

    // Whether a symbol drawn after mark `below` meets a figure.
    private bool IsUnderAMark(in PxBox figure, WorldPoint at, int below, ReadOnlySpan<ChosenMark> marks)
    {
        long column = _marks.Cell(at.X), row = _marks.Cell(at.Y);
        for (long y = row - 1; y <= row + 1; y++)
        {
            for (long x = column - 1; x <= column + 1; x++)
            {
                for (int i = _marks.First(x, y); i >= 0; i = _marks.Next(i))
                {
                    if (i > below && Meets(figure, at, S57MarkLooks.HitBox(marks[i].Symbol.Shape), marks[i].At)) return true;
                }
            }
        }
        return false;
    }

    // In screen axes at the bearing chosen at, as MapCamera turns them.
    private bool Meets(in PxBox box, WorldPoint at, in PxBox other, WorldPoint there)
    {
        double x = (there.X - at.X) * _scale, y = (there.Y - at.Y) * _scale;
        return box.Meets(other, x * _cos + y * _sin, y * _cos - x * _sin, _slack);
    }
}
