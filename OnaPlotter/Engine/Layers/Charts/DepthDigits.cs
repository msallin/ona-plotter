using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The sprites the figures of depths are written with, white and tinted by the
/// quad, and their layout: large digits, then the tenth, small and lowered, or
/// after a point as large as the rest, and a line under the whole part of a
/// drying height. A tenth of 0 is not written. A figure is centred on its
/// position. It is written only when
/// <see cref="IsReady"/>: one with a digit missing would be another depth.
/// </summary>
internal sealed class DepthDigits
{
    /// <summary>The most quads a figure takes.</summary>
    public const int MaxQuads = 8;

    private const double FontPx = 11, TenthFontPx = 8.5, BoxRoomPx = 4;
    private const float Advance = 6.5f, TenthAdvance = 5, PointAdvance = 5;
    private const float TenthDropPx = 3, DryLineDropPx = 6.5f;
    private const double DryLineBoxPx = 10;
    // Below a figure's position: its baseline, the lower tenth's, and the drying
    // line's edge. The top of a digit is as far above it as the baseline below.
    private const float BaselinePx = 4, TenthBottomPx = 6.1f, DryLineBottomPx = 7.2f;

    private readonly AtlasSprite[] _large;
    private readonly AtlasSprite[] _small;
    private readonly AtlasSprite _point;
    private readonly AtlasSprite _dryLine;

    public DepthDigits(SpriteAtlas atlas)
    {
        _large = [.. Enumerable.Range(0, 10).Select(_ => new AtlasSprite(atlas))];
        _small = [.. Enumerable.Range(0, 10).Select(_ => new AtlasSprite(atlas))];
        _point = new AtlasSprite(atlas);
        _dryLine = new AtlasSprite(atlas);
    }

    /// <summary>Whether the atlas has every sprite.</summary>
    public bool IsReady
    {
        get
        {
            for (int i = 0; i < 10; i++)
                if (_large[i].Rect.IsEmpty || _small[i].Rect.IsEmpty) return false;
            return !_point.Rect.IsEmpty && !_dryLine.Rect.IsEmpty;
        }
    }

    /// <summary>Asks the atlas for the sprites, at first and again after a
    /// theme change, which drops what nobody asks for.</summary>
    public void Ask()
    {
        for (int i = 0; i < 10; i++)
        {
            var shape = SpriteShape.ChartDigit0 + i;
            _large[i].Ask(Spec(shape, FontPx + BoxRoomPx));
            _small[i].Ask(Spec(shape, TenthFontPx + BoxRoomPx));
        }
        _point.Ask(Spec(SpriteShape.ChartPoint, FontPx + BoxRoomPx));
        _dryLine.Ask(Spec(SpriteShape.ChartDryLine, DryLineBoxPx));
    }

    private static SpriteSpec Spec(SpriteShape shape, double size) => new(shape, size, 0, Rgba.White, Rgba.White);

    /// <summary>The CSS px a figure is wide.</summary>
    public static float Width(DepthFigure figure, bool lowersTenths)
    {
        float width = Digits(figure.Whole) * Advance;
        if (figure.Tenth <= 0) return width;
        return width + (lowersTenths ? TenthAdvance : PointAdvance + Advance);
    }

    /// <summary>What a figure covers.</summary>
    public static PxBox Box(DepthFigure figure, bool lowersTenths)
    {
        float half = Width(figure, lowersTenths) / 2;
        float bottom = figure.IsDrying ? DryLineBottomPx : figure.Tenth > 0 && lowersTenths ? TenthBottomPx : BaselinePx;
        return new PxBox(-half, -BaselinePx, half, bottom);
    }

    /// <summary>Writes a figure's quads into <paramref name="records"/>, room for
    /// <see cref="MaxQuads"/>, centred on (<paramref name="x"/>,
    /// <paramref name="y"/>) and upright on the screen; returns how
    /// many.</summary>
    public int Write(Span<float> records, float x, float y, DepthFigure figure, bool lowersTenths, Rgba ink)
    {
        int digits = Digits(figure.Whole);
        float left = -Width(figure, lowersTenths) / 2;
        int n = 0;
        if (figure.IsDrying)
        {
            var rect = _dryLine.Rect;
            var record = Record(records, n++);
            float width = digits * Advance, quad = (float)(width * rect.WidthPx / DryLineBoxPx);
            QuadRecord.WriteSprite(record, x, y, rect, left + width / 2, DryLineDropPx, 0, northUp: false, ink);
            record[QuadRecord.OffsetX] = left + width / 2 - quad / 2;
            record[QuadRecord.OffsetW] = quad;
        }
        int scale = 1;
        for (int i = 1; i < digits; i++) scale *= 10;
        for (; scale > 0; scale /= 10, left += Advance)
            Glyph(records, n++, x, y, _large[figure.Whole / scale % 10], left + Advance / 2, 0, ink);
        if (figure.Tenth <= 0) return n;
        if (lowersTenths)
        {
            Glyph(records, n++, x, y, _small[figure.Tenth], left + TenthAdvance / 2, TenthDropPx, ink);
            return n;
        }
        Glyph(records, n++, x, y, _point, left + PointAdvance / 2, 0, ink);
        Glyph(records, n++, x, y, _large[figure.Tenth], left + PointAdvance + Advance / 2, 0, ink);
        return n;
    }

    // Five for a drying height cut at the largest a figure has, rounded up.
    private static int Digits(int whole) => whole >= 10_000 ? 5 : whole >= 1000 ? 4 : whole >= 100 ? 3 : whole >= 10 ? 2 : 1;

    private static Span<float> Record(Span<float> records, int n) => records.Slice(n * QuadRecord.Floats, QuadRecord.Floats);

    private static void Glyph(Span<float> records, int n, float x, float y, AtlasSprite sprite, float offsetX, float offsetY, Rgba ink) =>
        QuadRecord.WriteSprite(Record(records, n), x, y, sprite.Rect, offsetX, offsetY, 0, northUp: false, ink);
}
