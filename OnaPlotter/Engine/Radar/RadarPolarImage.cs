using System.Numerics;

using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Radar;

/// <summary>
/// One radar picture in polar form: a byte per (north-up spoke, range
/// cell), rows of <see cref="CellsPerSpoke"/> cells, row r the spoke r
/// spokes clockwise from true north, cell 0 at the antenna and the last
/// cell at the picture's rim. A renderer uploads the rows that changed
/// (<see cref="TryTakeDirtyRun"/>) as a texture and colours it through
/// <see cref="Palette"/>; this type never touches a GPU or a canvas.
/// <para>It holds the paint rules of <c>radarPaint.js</c>, which paints
/// the same spokes onto a square canvas of radius
/// <see cref="CellsPerSpoke"/> pixels; the cells here are that canvas's
/// radii, so both show the same echoes:</para>
/// <list type="bullet">
/// <item>Placement: <see cref="RadarSpokeMath.ComputeSpokeIndex"/> (wire
/// bearing, own true heading, helm trim); a spoke with no north-up place
/// is not painted.</item>
/// <item>Cell reduction: a spoke of any length spans the full radius.
/// Cell p takes the spoke bytes <c>[p * len / cells, (p + 1) * len /
/// cells)</c>, at least one; the byte with the highest
/// <see cref="RadarPalette.Priority"/> wins (the first on a tie), so a
/// one-cell target survives the reduction.</item>
/// <item>Write rule (the JS spoke stamp): an echo (a byte the palette
/// colours) writes its byte and the spoke's sequence number; a byte that
/// paints nothing (transparent, or hidden by the clutter filter) clears a
/// cell to 0 only when the cell's echo is more than half a revolution
/// old, so two spokes landing on one row within a sweep (heading jitter)
/// keep each other's echoes.</item>
/// <item>Sparse radars (<c>hasSparseSpokes</c>) fill the rows back to
/// the previous painted spoke when the gap is under 1/32 of a
/// revolution; a larger jump is a dropped frame or a heading step.
/// Another radar's skipped rows only lose what is over two revolutions
/// old.</item>
/// <item>True motion: a painted row stays where the antenna was, whatever
/// the boat does next (<see cref="MoveAntenna"/>, <see cref="Origins"/>).
/// The canvas, which moves with the boat, has no such thing.</item>
/// </list>
/// <para>A cell holds 0 or a byte that was an echo when it was painted,
/// with its age in the stamp; paint never stores a byte the palette hides
/// at that moment. A palette change can hide a stored echo afterwards (the
/// clutter filter turned on): that cell then holds a hidden byte until its
/// row is repainted past half a revolution, and the clear test reads the
/// stored byte, not the palette, so it still expires on time and cannot
/// reappear old when the filter goes off. Storing bytes rather than
/// colours lets a clutter-filter change apply to the whole picture as soon
/// as the renderer takes the new LUT. Byte 0 is "no echo": a legend that
/// colours byte 0 colours every cell never painted or cleared, where the
/// JS canvas, which starts and clears transparent, shows nothing.</para>
/// <para>The checks on a spoke (angle and painted bearing inside the
/// revolution, data present) belong to <see cref="RadarFrameProcessor"/>,
/// the only caller; <see cref="PaintSpoke"/> assumes them. Memory: 5 bytes
/// per cell (byte plus stamp), 2.5 MB at 2048 spokes x 256 cells, and 5 per
/// row for the origins.
/// <see cref="PaintSpoke"/> allocates nothing.</para>
/// </summary>
public sealed class RadarPolarImage
{
    // Largest gap between two received spokes, as a fraction of a
    // revolution, whose rows go with the spoke after it: filled for a sparse
    // radar, only placed for another.
    private const double MaxShortGapFraction = 1.0 / 32;

    private readonly byte[] _cells;
    private readonly uint[] _stamp;
    private readonly byte[] _reduced;
    private readonly ulong[] _dirty;
    private readonly int _halfRevolution;
    private readonly bool _hasSparseSpokes;
    private readonly Action<int> _clearRow;

    // Revolutions counted from 1; a stamp of 0 means "never painted".
    private uint _sweep = 1;
    // Bow-relative angle of the previous spoke; its wrap steps _sweep,
    // independent of heading. -1: none since the last reset.
    private long _lastWireAngle = -1;
    // North-up row of the previous painted spoke, the sparse fill's
    // anchor. -1: none.
    private int _lastDisplayIndex = -1;
    // Echoes stamped below this are from before the last KeepAsOld; 0: none.
    private uint _oldBelow;

    /// <param name="spokesPerRevolution">Rows; the radar's spoke count.</param>
    /// <param name="maxSpokeLength">The radar's longest spoke in cells;
    /// the picture keeps a quarter of it (see <see cref="CellsFor"/>).</param>
    /// <param name="hasSparseSpokes">Fill short gaps between spokes.</param>
    /// <param name="legend">The radar's legend; null for the fallback palette.</param>
    /// <param name="clutterFilter">Hide normal returns below the legend's
    /// <c>mediumReturn</c>.</param>
    /// <exception cref="ArgumentOutOfRangeException">A geometry
    /// <see cref="IsSupported"/> refuses; see <see cref="TryCreate"/>.</exception>
    public RadarPolarImage(int spokesPerRevolution, int maxSpokeLength, bool hasSparseSpokes,
        RadarLegend? legend, bool clutterFilter)
    {
        if (!IsSupported(spokesPerRevolution, maxSpokeLength))
        {
            throw new ArgumentOutOfRangeException(nameof(spokesPerRevolution),
                $"{spokesPerRevolution} spokes of {maxSpokeLength} cells is no picture this image holds "
                + $"(1 to {RadarOverlayLimits.MaxSpokesPerRevolution} spokes, a length of 0 to {RadarOverlayLimits.MaxSpokeLength}).");
        }
        Spokes = spokesPerRevolution;
        CellsPerSpoke = CellsFor(maxSpokeLength);
        _hasSparseSpokes = hasSparseSpokes;
        _halfRevolution = spokesPerRevolution >> 1;
        _cells = new byte[Spokes * CellsPerSpoke];
        _stamp = new uint[_cells.Length];
        _reduced = new byte[CellsPerSpoke];
        _dirty = new ulong[(Spokes + 63) / 64];
        Palette = new RadarPalette(legend, clutterFilter);
        Origins = new RadarSpokeOrigins(Spokes, CellsPerSpoke);
        _clearRow = row => ClearRow(row);
    }

    /// <summary>Whether a radar of this geometry fits a picture: at least
    /// one spoke, a non-negative spoke length, neither past
    /// <see cref="RadarOverlayLimits"/> (8192 spokes of 1024 cells, 42 MB
    /// with the stamps; <see cref="RadarSpokeOrigins"/> holds no longer
    /// offsets). Capabilities come from the server; a renderer asks this (or
    /// <see cref="TryCreate"/>) and shows "radar not supported" for a
    /// false instead of catching.</summary>
    public static bool IsSupported(int spokesPerRevolution, int maxSpokeLength)
        => spokesPerRevolution is >= 1 and <= RadarOverlayLimits.MaxSpokesPerRevolution
           && maxSpokeLength is >= 0 and <= RadarOverlayLimits.MaxSpokeLength;

    /// <summary>The picture for a radar, or false when
    /// <see cref="IsSupported"/> refuses its geometry.</summary>
    public static bool TryCreate(int spokesPerRevolution, int maxSpokeLength, bool hasSparseSpokes,
        RadarLegend? legend, bool clutterFilter, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RadarPolarImage? image)
    {
        image = IsSupported(spokesPerRevolution, maxSpokeLength)
            ? new RadarPolarImage(spokesPerRevolution, maxSpokeLength, hasSparseSpokes, legend, clutterFilter)
            : null;
        return image is not null;
    }

    /// <summary>Rows: the radar's spokes per revolution.</summary>
    public int Spokes { get; }

    /// <summary>Cells per row: a quarter of <c>maxSpokeLength</c>, the JS
    /// canvas radius. The picture is shown at roughly screen size, so a
    /// finer radial resolution is invisible while memory and uploads grow
    /// with it.</summary>
    public int CellsPerSpoke { get; }

    /// <summary>Byte -> colour LUT and byte -> priority of this picture.</summary>
    public RadarPalette Palette { get; }

    /// <summary>Where the antenna was for each row, from where it is now.</summary>
    public RadarSpokeOrigins Origins { get; }

    /// <summary>Every cell, row-major (<see cref="Spokes"/> rows of
    /// <see cref="CellsPerSpoke"/>).</summary>
    public ReadOnlySpan<byte> Cells => _cells;

    /// <summary>Whether any row changed since the dirty rows were last taken (tests).</summary>
    internal bool HasDirtyRows
    {
        get
        {
            foreach (ulong word in _dirty)
                if (word != 0) return true;
            return false;
        }
    }

    /// <summary>Test hook: sees every painted wedge and every reset.</summary>
    internal IRadarPaintObserver? Observer { get; set; }

    /// <summary>Test hook: the revolution counter, to reach the stamp
    /// overflow without painting 67 million revolutions.</summary>
    internal uint Sweep
    {
        get => _sweep;
        set => _sweep = value;
    }

    /// <summary>Cells per row for a radar's <c>maxSpokeLength</c>:
    /// <c>max(1, maxSpokeLength / 4)</c>, as radarPaint.js sizes its
    /// canvas (side <c>max(2, (len &gt;&gt; 2) &lt;&lt; 1)</c>, radius half of it).</summary>
    public static int CellsFor(int maxSpokeLength) => Math.Max(1, maxSpokeLength >> 2);

    /// <summary>One row of <see cref="Cells"/>.</summary>
    public ReadOnlySpan<byte> Row(int spoke) => _cells.AsSpan(spoke * CellsPerSpoke, CellsPerSpoke);

    /// <summary>
    /// The cells of rows <paramref name="firstRow"/> to
    /// <paramref name="firstRow"/> + <paramref name="rowCount"/> - 1 as a
    /// view over the picture's own array, for a texture upload without a
    /// copy: an <see cref="ArraySegment{T}"/> marshals to JS as a memory
    /// view (<c>[JSMarshalAs&lt;JSType.MemoryView&gt;]</c>). Valid until the
    /// next paint or reset; pass the runs <see cref="TryTakeDirtyRun"/>
    /// hands out.
    /// </summary>
    public ArraySegment<byte> RowRun(int firstRow, int rowCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstRow);
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstRow + rowCount, Spokes, nameof(rowCount));
        return new ArraySegment<byte>(_cells, firstRow * CellsPerSpoke, rowCount * CellsPerSpoke);
    }

    /// <summary>The helm's "Hide weak radar returns".</summary>
    public void SetClutterFilter(bool enabled) => Palette.Set(Palette.Legend, enabled);

    /// <summary>
    /// Paints one spoke: steps the revolution counter on an angle wrap,
    /// then paints the spoke's row, widened back to the previous spoke
    /// when a sparse radar left a short gap. Port of
    /// <c>RadarPainter.paintSpoke</c>.
    /// </summary>
    /// <param name="angle">Bow-relative wire angle, below <see cref="Spokes"/>.</param>
    /// <param name="bearing">The wire bearing; null when absent, below
    /// <see cref="Spokes"/> when it is the one painted. The caller has
    /// refused any other spoke (<see cref="RadarSpokeMath.SpokeInRange"/>):
    /// wrapping it would paint it at a wrong bearing.</param>
    /// <param name="data">The spoke's bytes, at least one; the last sits at
    /// the rim.</param>
    /// <param name="headingOffsetSpokes">Own true heading in spokes
    /// (<see cref="RadarSpokeMath.HeadingOffset"/>, once per frame); null
    /// when unknown.</param>
    /// <param name="useWireBearing">The helm trusts the wire bearing.</param>
    /// <param name="alignmentSpokes">The helm trim in spokes
    /// (<see cref="RadarSpokeMath.BearingTrimSpokes"/>).</param>
    /// <returns>False when the spoke has no north-up place (no true heading
    /// and no wire bearing); nothing was painted.</returns>
    public bool PaintSpoke(uint angle, uint? bearing, ReadOnlySpan<byte> data, int? headingOffsetSpokes,
        bool useWireBearing, int alignmentSpokes)
    {
        int n = Spokes;
        if (_lastWireAngle >= 0 && angle < _lastWireAngle - n / 2.0)
        {
            StepSweep(1);
        }
        _lastWireAngle = angle;
        uint seq = (uint)(_sweep * (long)n + angle);

        int index = RadarSpokeMath.ComputeSpokeIndex(angle, bearing, headingOffsetSpokes, n, useWireBearing, alignmentSpokes);
        if (index < 0)
        {
            // No anchor to fill from once painting resumes.
            _lastDisplayIndex = -1;
            return false;
        }

        int first = index;
        int count = 1;
        int last = _lastDisplayIndex;
        int gap = last < 0 ? 0 : (index - last + n) % n;
        if (gap > 1 && gap < n * MaxShortGapFraction)
        {
            if (_hasSparseSpokes)
            {
                first = last + 1;
                count = gap;
            }
            else
            {
                PlaceSkipped(last + 1, gap - 1, seq);
            }
        }
        _lastDisplayIndex = index;
        Reduce(data);
        Observer?.Painted(first % n, count, seq, _reduced);
        for (int k = 0; k < count; k++)
        {
            int row = (first + k) % n;
            WriteRow(row, seq);
            Origins.Place(row, HasEchoes(row));
        }
        return true;
    }

    // Rows a radar sends no spoke for come along with their neighbours: left
    // behind, their origins would lead the shader's search astray from the
    // echoes beside them. One with echoes keeps its own, but an echo two
    // revolutions old goes: after a turn a radar that skips spokes can miss
    // the rows it painted before.
    private void PlaceSkipped(int first, int count, uint seq)
    {
        uint keepFrom = (uint)Math.Max(0, seq - 2L * Spokes);
        for (int k = 0; k < count; k++)
        {
            int row = (first + k) % Spokes;
            ClearBefore(row, keepFrom);
            if (!HasEchoes(row)) Origins.Place(row, hasEchoes: false);
        }
    }

    /// <summary>The boat moved by so many cells east and south since the
    /// last call: what is painted stays over the ground, and an echo whose
    /// spoke was sent a whole radius away or more is gone.</summary>
    public void MoveAntenna(double cellsX, double cellsY) => Origins.Move(cellsX, cellsY, _clearRow);

    /// <summary>
    /// Blanks the picture and every piece of per-revolution paint state:
    /// cells, stamps, revolution counter and the sparse-fill anchor. Used
    /// whenever the cells stop describing the current geometry (range
    /// change, lost stream, heading lost). Rows that held anything become
    /// dirty.
    /// </summary>
    public void Reset()
    {
        Observer?.Reset();
        for (int row = 0; row < Spokes; row++) ClearRow(row);
        Origins.Reset();
        Array.Clear(_stamp);
        _sweep = 1;
        _oldBelow = 0;
        _lastWireAngle = -1;
        _lastDisplayIndex = -1;
    }

    /// <summary>
    /// The stream paused with the picture kept: every echo in it is old from
    /// here on. A spoke painted next replaces its row whole, whatever the
    /// angle the pause ended at, and fills no gap from a spoke before it;
    /// <see cref="ClearOld"/> takes what was not repainted, and a row a spoke
    /// skips on resuming can lose its echoes at once. Clears what is
    /// still old from an earlier call first, so no echo stays over two pauses.
    /// </summary>
    public void KeepAsOld()
    {
        ClearOld();
        // Two, so every stamp is more than half a revolution back.
        StepSweep(2);
        _oldBelow = (uint)(_sweep * (long)Spokes);
        _lastWireAngle = -1;
        _lastDisplayIndex = -1;
    }

    /// <summary>Clears the echoes no spoke repainted since
    /// <see cref="KeepAsOld"/>; their rows become dirty.</summary>
    public void ClearOld()
    {
        if (_oldBelow == 0) return;
        for (int row = 0; row < Spokes; row++) ClearBefore(row, _oldBelow);
        _oldBelow = 0;
    }

    // Clears the row's echoes stamped below the limit.
    private void ClearBefore(int row, uint limit)
    {
        int cells = CellsPerSpoke;
        var rowCells = _cells.AsSpan(row * cells, cells);
        var rowStamp = _stamp.AsSpan(row * cells, cells);
        bool changed = false;
        for (int p = 0; p < cells; p++)
        {
            if (rowCells[p] == 0 || rowStamp[p] >= limit) continue;
            rowCells[p] = 0;
            changed = true;
        }
        if (!changed) return;
        MarkDirty(row);
        if (!HasEchoes(row)) Origins.Emptied(row);
    }

    // Counts revolutions on. Before the sequence number would overflow the
    // stamp it starts over with every stamp "never", so every echo is old
    // while any is.
    private void StepSweep(int revolutions)
    {
        long sweep = (long)_sweep + revolutions;
        if ((sweep + 1) * Spokes <= uint.MaxValue)
        {
            _sweep = (uint)sweep;
            return;
        }
        _sweep = 1;
        Array.Clear(_stamp);
        if (_oldBelow != 0) _oldBelow = (uint)Spokes;
    }

    /// <summary>
    /// Takes the next run of consecutive dirty rows (lowest first) and
    /// marks them clean. Call until it returns false to collect every
    /// row painted since the last call. A run never wraps past the last
    /// row; a sweep across north comes as two runs.
    /// </summary>
    public bool TryTakeDirtyRun(out int firstRow, out int rowCount)
    {
        for (int w = 0; w < _dirty.Length; w++)
        {
            if (_dirty[w] == 0) continue;
            firstRow = w * 64 + BitOperations.TrailingZeroCount(_dirty[w]);
            int row = firstRow;
            while (row < Spokes && IsDirty(row))
            {
                _dirty[row >> 6] &= ~(1UL << (row & 63));
                row++;
            }
            rowCount = row - firstRow;
            return true;
        }
        firstRow = 0;
        rowCount = 0;
        return false;
    }

    // Cell p of the row: the highest-priority byte of the spoke bytes
    // [p * len / cells, (p + 1) * len / cells), at least one. The bounds are
    // stepped in whole numbers, `over` the remainder: a rounded quotient can
    // end the last cell one byte short and lose an echo at the rim (107 bytes
    // into 26 cells).
    // Example: 512 bytes into 128 cells -> cell 3 reduces bytes 12..15.
    private void Reduce(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<ushort> priority = Palette.Priority;
        int cells = CellsPerSpoke;
        (int whole, int rest) = Math.DivRem(data.Length, cells);
        int next = 0;
        int over = 0;
        for (int p = 0; p < cells; p++)
        {
            int c0 = next;
            next += whole;
            over += rest;
            if (over >= cells)
            {
                over -= cells;
                next++;
            }
            int c1 = Math.Max(next, c0 + 1);
            byte best = data[c0];
            int bestPriority = priority[best];
            for (int c = c0 + 1; c < c1; c++)
            {
                byte v = data[c];
                if (priority[v] > bestPriority)
                {
                    bestPriority = priority[v];
                    best = v;
                }
            }
            _reduced[p] = best;
        }
    }

    // Writes the reduced spoke into one row under the stamp rule; a row
    // whose bytes all stay is not marked dirty (open water costs no upload).
    private void WriteRow(int row, uint seq)
    {
        ReadOnlySpan<uint> rgba = Palette.Rgba;
        int cells = CellsPerSpoke;
        var rowCells = _cells.AsSpan(row * cells, cells);
        var rowStamp = _stamp.AsSpan(row * cells, cells);
        bool changed = false;
        for (int p = 0; p < cells; p++)
        {
            byte b = _reduced[p];
            byte current = rowCells[p];
            if (rgba[b] != 0)
            {
                rowStamp[p] = seq;
                if (current == b) continue;
                rowCells[p] = b;
            }
            else
            {
                // The stored byte, not the palette: an echo the filter now
                // hides still ages out. Signed: within a sweep an angle can
                // step back a spoke, making this sequence number lower than
                // the stamp.
                if (current == 0 || (long)seq - rowStamp[p] <= _halfRevolution) continue;
                rowCells[p] = 0;
            }
            changed = true;
        }
        if (changed) MarkDirty(row);
    }

    private void ClearRow(int row)
    {
        if (!HasEchoes(row)) return;
        _cells.AsSpan(row * CellsPerSpoke, CellsPerSpoke).Clear();
        MarkDirty(row);
    }

    private bool HasEchoes(int row) =>
        _cells.AsSpan(row * CellsPerSpoke, CellsPerSpoke).ContainsAnyExcept((byte)0);

    private void MarkDirty(int row) => _dirty[row >> 6] |= 1UL << (row & 63);

    private bool IsDirty(int row) => (_dirty[row >> 6] & (1UL << (row & 63))) != 0;
}

/// <summary>Sees what a <see cref="RadarPolarImage"/> paints, for the
/// cell oracle test: each wedge with the reduced cells written into its
/// rows, and each reset.</summary>
internal interface IRadarPaintObserver
{
    void Painted(int firstRow, int rowCount, uint sequence, ReadOnlySpan<byte> cells);

    void Reset();
}
