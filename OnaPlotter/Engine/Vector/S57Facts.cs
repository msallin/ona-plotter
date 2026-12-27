using System.Buffers.Binary;

namespace OnaPlotter.Engine.Vector;

/// <summary>The attributes of a mark of an electronic chart that are read: for
/// its symbol, and for its popup. <see cref="NationalName"/> and
/// <see cref="NationalNote"/> stand in where <see cref="Name"/> and
/// <see cref="Note"/> are not there, and are kept as those.
/// <see cref="Depth"/> is not kept: the mark has it.</summary>
internal enum S57Fact : byte
{
    /// <summary>An attribute that is not read.</summary>
    None,
    Name,
    NationalName,
    Shape,
    Colour,
    Pattern,
    /// <summary>The CAT attribute of the mark's class.</summary>
    Category,
    Rhythm,
    Group,
    Period,
    Height,
    Range,
    SectorFrom,
    SectorTo,
    Orientation,
    WaterLevel,
    Depth,
    DepthQuality,
    /// <summary>How a light shows (LITVIS).</summary>
    Visibility,
    Status,
    Note,
    NationalNote,
    Count,
}

/// <summary>The S-57 object class of a mark: the layer it is in.</summary>
public enum S57Class : byte
{
    BoyLat,
    BoyCar,
    BoyIsd,
    BoySaw,
    BoySpp,
    BoyInb,
    MorFac,
    LitFlt,
    LitVes,
    BcnLat,
    BcnCar,
    BcnIsd,
    BcnSaw,
    BcnSpp,
    DayMar,
    TopMar,
    Lights,
    Wrecks,
    Obstrn,
    UwtRoc,
    LndAre,
    Soundg,
}

/// <summary>
/// Reads the facts of one mark from the bytes <see cref="S57MarkReader"/> wrote:
/// the class, a count, and each fact as its id and either a number or a text.
/// </summary>
internal ref struct S57FactReader
{
    private readonly ReadOnlySpan<byte> _bytes;
    private int _at, _left;

    /// <param name="facts">The facts of a tile from the mark's
    /// <see cref="S57Mark.Facts"/> on.</param>
    public S57FactReader(ReadOnlySpan<byte> facts)
    {
        _bytes = facts;
        Class = (S57Class)facts[0];
        _left = facts[1];
        _at = 2;
    }

    public S57Class Class { get; }

    /// <summary>The next fact: <paramref name="text"/> is its UTF-8, or empty
    /// for one that is a number, which <paramref name="number"/> then
    /// is.</summary>
    public bool TryRead(out S57Fact fact, out double number, out ReadOnlySpan<byte> text)
    {
        fact = S57Fact.None;
        number = double.NaN;
        text = default;
        if (_left == 0) return false;
        _left--;
        fact = (S57Fact)_bytes[_at];
        bool isNumber = _bytes[_at + 1] != 0;
        _at += 2;
        if (isNumber)
        {
            number = BinaryPrimitives.ReadDoubleLittleEndian(_bytes[_at..]);
            _at += sizeof(double);
            return true;
        }
        int length = BinaryPrimitives.ReadUInt16LittleEndian(_bytes[_at..]);
        text = _bytes.Slice(_at + sizeof(ushort), length);
        _at += sizeof(ushort) + length;
        return true;
    }
}
