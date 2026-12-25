using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Radar;

/// <summary>
/// Where the antenna was when each row of a <see cref="RadarPolarImage"/>
/// was painted, relative to where it is now: the picture in true motion. A
/// row painted now has its origin on the antenna; when that moves, the
/// rows already painted stay over the ground, so their origins shift the
/// other way (<see cref="Move"/>). A row not painted yet shifts with them:
/// the shader finds a spoke through the origins of the rows beside it, so
/// in a first sweep those may not say "on the antenna".
/// <para>Offsets are in range cells, x east and y south, in steps of
/// 1 / <see cref="StepsPerCell"/> cell, two numbers a row, biased by
/// <see cref="Bias"/> into 16 bits. <see cref="Texels"/> is them as RGBA8
/// texels, x low byte, x high, y low, y high, row r at texel
/// (r mod <see cref="TextureWidth"/>, r / <see cref="TextureWidth"/>); the
/// radar shader reads them back.</para>
/// <para>Example: the antenna moves 2 cells north, so every painted row's
/// origin is 2 cells further south, y + 32 steps.</para>
/// </summary>
public sealed class RadarSpokeOrigins
{
    /// <summary>Steps an offset is kept in, per range cell: an echo lands
    /// within a 16th of a cell of its place.</summary>
    public const int StepsPerCell = 16;

    /// <summary>The stored value of offset 0. The largest picture's radius,
    /// 1024 cells, is 16384 steps, so every offset short of it fits.</summary>
    public const int Bias = 32768;

    /// <summary>Texels, one a row of the picture, per texture row.</summary>
    public const int TextureWidth = 64;

    // x and y of row r at 2r and 2r + 1, biased; whole texture rows.
    private readonly ushort[] _offsets;
    // Rows that hold an echo: only those widen the picture and are cleared
    // when out of reach.
    private readonly bool[] _hasEchoes;
    private readonly long _radiusSteps;
    // What rounding to steps left over, so small moves add up.
    private double _restX;
    private double _restY;

    public RadarSpokeOrigins(int spokes, int cellsPerSpoke)
    {
        _hasEchoes = new bool[spokes];
        _radiusSteps = (long)cellsPerSpoke * StepsPerCell;
        TextureHeight = (spokes + TextureWidth - 1) / TextureWidth;
        _offsets = new ushort[TextureWidth * TextureHeight * 2];
        Array.Fill(_offsets, (ushort)Bias);
    }

    public int TextureHeight { get; }

    /// <summary>Moves whenever <see cref="Texels"/> changed.</summary>
    public int Version { get; private set; }

    /// <summary>No origin of a row with echoes lies further from the antenna than
    /// this many cells: how far the picture reaches past its radius.</summary>
    public int MaxOffsetCells { get; private set; }

    /// <summary>The offsets as the texture's bytes (WASM and every machine
    /// the tests run on are little-endian).</summary>
    public ReadOnlySpan<byte> Texels => MemoryMarshal.AsBytes<ushort>(_offsets);

    /// <summary>Row <paramref name="row"/>'s origin from the antenna, in cells.</summary>
    internal (double X, double Y) Of(int row) =>
        ((_offsets[2 * row] - Bias) / (double)StepsPerCell, (_offsets[2 * row + 1] - Bias) / (double)StepsPerCell);

    /// <summary>Row <paramref name="row"/> was painted with the antenna where it is.</summary>
    public void Place(int row, bool hasEchoes)
    {
        _hasEchoes[row] = hasEchoes;
        Set(row, 0, 0);
    }

    /// <summary>Row <paramref name="row"/> lost its last echo; its origin stays.</summary>
    public void Emptied(int row) => _hasEchoes[row] = false;

    /// <summary>
    /// The antenna moved by so many cells east and south: the rows stay
    /// where they were. One whose origin comes to lie the picture's radius
    /// or more behind starts on the antenna again; if it held echoes,
    /// <paramref name="outOfReach"/> is told, to clear them.
    /// </summary>
    public void Move(double cellsX, double cellsY, Action<int> outOfReach)
    {
        _restX += cellsX * StepsPerCell;
        _restY += cellsY * StepsPerCell;
        double stepsX = Math.Round(_restX), stepsY = Math.Round(_restY);
        if (stepsX == 0 && stepsY == 0) return;
        _restX -= stepsX;
        _restY -= stepsY;
        double furthest = 0;
        for (int row = 0; row < _hasEchoes.Length; row++)
        {
            double x = _offsets[2 * row] - Bias - stepsX, y = _offsets[2 * row + 1] - Bias - stepsY;
            double squared = x * x + y * y;
            if (squared < (double)_radiusSteps * _radiusSteps)
            {
                if (_hasEchoes[row]) furthest = Math.Max(furthest, squared);
                Set(row, (int)x, (int)y);
            }
            else
            {
                Set(row, 0, 0);
                if (_hasEchoes[row]) outOfReach(row);
                _hasEchoes[row] = false;
            }
        }
        MaxOffsetCells = (int)Math.Ceiling(Math.Sqrt(furthest) / StepsPerCell);
    }

    /// <summary>Every origin on the antenna, no row with echoes.</summary>
    public void Reset()
    {
        for (int row = 0; row < _hasEchoes.Length; row++) Set(row, 0, 0);
        Array.Clear(_hasEchoes);
        _restX = _restY = 0;
        MaxOffsetCells = 0;
    }

    private void Set(int row, int x, int y)
    {
        ushort u = (ushort)(x + Bias), v = (ushort)(y + Bias);
        if (_offsets[2 * row] == u && _offsets[2 * row + 1] == v) return;
        _offsets[2 * row] = u;
        _offsets[2 * row + 1] = v;
        Version++;
    }
}
