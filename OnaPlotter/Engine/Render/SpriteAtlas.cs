using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Engine.Render;

/// <summary>Shapes the renderer rasterises into the atlas (<c>glAtlas.js</c>
/// draws each with Canvas 2D at the device pixel ratio, synchronously).
/// When adding a shape: add it here, then its drawing in <c>glAtlas.js</c>
/// <c>drawSprite</c>, and any glow or shadow room in
/// <c>SpriteAtlas.MarginPx</c>.</summary>
public enum SpriteShape
{
    /// <summary>A disc of diameter <see cref="SpriteSpec.SizePx"/> with a
    /// stroke centred on its edge (<see cref="SpriteSpec.StrokePx"/>).</summary>
    Circle = 0,
    /// <summary>The vessel chevron, pointing up in a
    /// <see cref="SpriteSpec.SizePx"/> square: the polygon <c>0,-(h-2)
    /// h-6,h-4 0,h-8 -(h-6),h-4</c> (h = size / 2) over a dark halo, filled
    /// with <see cref="SpriteSpec.Fill"/>, outlined and faded by
    /// <see cref="SpriteSpec.Variant"/>, with the ship-type glyph of
    /// <see cref="SpriteSpec.Category"/>. <see cref="SpriteSpec.StrokePx"/>
    /// and <see cref="SpriteSpec.Stroke"/> are not used: the outline is the
    /// variant's.</summary>
    Chevron = 2,
    /// <summary>The radar (ARPA) target in a <see cref="SpriteSpec.SizePx"/>
    /// square: an open triangle <c>0,-(h-3) h-4,h-5 -(h-4),h-5</c> stroked in
    /// <see cref="SpriteSpec.Fill"/> over a dark halo, with a centre dot.</summary>
    RadarTarget = 3,
    /// <summary>The distress-beacon bullseye (two red rings with a red glow),
    /// 44 px across and fixed in colour; this one carries no category text.
    /// Its siblings below add the category inside.</summary>
    Beacon = 4,
    /// <summary><see cref="Beacon"/> reading "SART".</summary>
    SartBeacon = 5,
    /// <summary><see cref="Beacon"/> reading "MOB".</summary>
    MobBeacon = 6,
    /// <summary><see cref="Beacon"/> reading "EPIRB".</summary>
    EpirbBeacon = 7,
    /// <summary>The "×" of a closest-approach point: two strokes of
    /// <see cref="SpriteSpec.StrokePx"/> in <see cref="SpriteSpec.Fill"/>, with
    /// a dark shadow, in a <see cref="SpriteSpec.SizePx"/> square.</summary>
    Cross = 8,

    // The aids to navigation, each in its fixed IALA colours in its
    // 28 px box (SpriteSpec.SizePx 28); Fill and Stroke are not used.
    // SpriteVariant.Virtual dashes the outline.

    /// <summary>North cardinal: black over yellow, reading "N".</summary>
    AtonNorth = 9,
    /// <summary>East cardinal: black over black, reading "E".</summary>
    AtonEast = 10,
    /// <summary>South cardinal: yellow over black, reading "S".</summary>
    AtonSouth = 11,
    /// <summary>West cardinal: yellow over yellow, reading "W".</summary>
    AtonWest = 12,
    /// <summary>Port lateral (Region A): a red can.</summary>
    AtonPort = 13,
    /// <summary>Starboard lateral (Region A): a green cone.</summary>
    AtonStarboard = 14,
    /// <summary>Port lateral (Region B): a green can.</summary>
    AtonPortB = 15,
    /// <summary>Starboard lateral (Region B): a red cone.</summary>
    AtonStarboardB = 16,
    /// <summary>Isolated danger: a black disc with a red band and "!".</summary>
    AtonIsolatedDanger = 17,
    /// <summary>Safe water: a white disc with a red vertical stripe.</summary>
    AtonSafeWater = 18,
    /// <summary>Special mark: a yellow disc with a black "X".</summary>
    AtonSpecial = 19,
    /// <summary>An AIS base station: a blue box with its antenna.</summary>
    AtonBaseStation = 20,
    /// <summary>An AtoN whose type is not known: a grey diamond.</summary>
    AtonUnknown = 21,

    // The marine points of interest, in their category colours with a white
    // edge; SpriteSpec.SizePx is the symbol's own box (28, 26 or 22 px). Fill
    // and Stroke are not used.

    /// <summary>Marine fuel: a blue disc reading "F" (28 px).</summary>
    PoiFuel = 22,
    /// <summary>Marina: a purple disc reading "M" (28 px).</summary>
    PoiMarina = 23,
    /// <summary>Harbour: a dark blue disc reading "H" (28 px).</summary>
    PoiHarbour = 24,
    /// <summary>Mooring: a green ball with its riser (22 px).</summary>
    PoiMooring = 25,
    /// <summary>Slipway: a brown triangle reading "S" (26 px).</summary>
    PoiSlipway = 26,
    /// <summary>Pier: a grey bar reading "P" (26 px).</summary>
    PoiPier = 27,
    /// <summary>Chandlery: a pink disc reading "C" (26 px).</summary>
    PoiChandlery = 28,
    /// <summary>Drinking water: a cyan disc reading "W" (22 px).</summary>
    PoiDrinkingWater = 29,
    /// <summary>Pump-out: a grey disc reading "PO" (22 px).</summary>
    PoiPumpOut = 30,

    /// <summary>The own boat without a true direction: a ring of radius
    /// <c>size / 2 - 6</c> over a dark halo, stroked white then in
    /// <see cref="SpriteSpec.Fill"/>, with a centre dot in the fill outlined
    /// white, in a <see cref="SpriteSpec.SizePx"/> square. It has no bow, so
    /// it is never turned. <see cref="SpriteSpec.StrokePx"/> and
    /// <see cref="SpriteSpec.Stroke"/> are not used.</summary>
    OwnRing = 31,

    // The annotations' symbols (glAnnotationSprites.js).

    /// <summary>A note's pin: a 22 x 28 px map pin with a sheet of paper on it, in
    /// <see cref="SpriteSpec.Fill"/>, edged in
    /// <see cref="SpriteSpec.Stroke"/>, centred in a 28 px box
    /// (<see cref="SpriteSpec.SizePx"/> 28) with its tip at the
    /// bottom.</summary>
    NotePin = 32,
    /// <summary>A hazard region's warning glyph: a red disc with a triangle,
    /// 24 px, in its own colours.</summary>
    RegionHazard = 33,
    /// <summary>The place-search pin: a 14 px dot edged in
    /// <see cref="SpriteSpec.Stroke"/> in a light blue halo.</summary>
    SearchPin = 34,

    // The wind barbs (glFlowSprites.js), one per 5 kn from WindBarb0 to
    // WindBarb100; those between have no name (WindBarb0 + knots / 5).

    /// <summary>A calm: a ring, 40 px square as every barb
    /// (<see cref="SpriteSpec.SizePx"/>), in <see cref="SpriteSpec.Fill"/>
    /// edged in <see cref="SpriteSpec.Stroke"/>.</summary>
    WindBarb0 = 35,
    /// <summary>100 kn: a staff that stands on the middle of the box's foot
    /// with two pennants on its right.</summary>
    WindBarb100 = 55,

    /// <summary>A current: an arrow up the whole <see cref="SpriteSpec.SizePx"/>
    /// square, in <see cref="SpriteSpec.Fill"/> edged in
    /// <see cref="SpriteSpec.Stroke"/>.</summary>
    CurrentArrow = 56,
    /// <summary>Water that stands: a dot in the middle of the same
    /// square.</summary>
    CurrentSlack = 57,

    // The symbols of an electronic chart (glChartSprites.js), one for each
    // S57Shape in the same order. Fill, Fill2 and Fill3 are the colours of a
    // mark's bands or a hazard's fill, a transparent one none, and Stroke is its
    // edge. SizePx is the box, centred on the position of the mark.

    /// <summary>The symbol of an islet.</summary>
    ChartIslet = 58,
    /// <summary>The symbol of a beacon on a stake.</summary>
    ChartStake = 59,
    /// <summary>The symbol of a beacon tower.</summary>
    ChartTower = 60,
    /// <summary>The symbol of a can buoy.</summary>
    ChartBuoyCan = 61,
    /// <summary>The symbol of a conical buoy.</summary>
    ChartBuoyCone = 62,
    /// <summary>The symbol of a spherical buoy.</summary>
    ChartBuoySphere = 63,
    /// <summary>The symbol of a pillar buoy.</summary>
    ChartBuoyPillar = 64,
    /// <summary>The symbol of a spar buoy.</summary>
    ChartBuoySpar = 65,
    /// <summary>The symbol of a barrel buoy.</summary>
    ChartBuoyBarrel = 66,
    /// <summary>The symbol of a super-buoy.</summary>
    ChartBuoySuper = 67,
    /// <summary>The symbol of a buoy of another shape.</summary>
    ChartBuoy = 68,
    /// <summary>The symbol of a triangle pointing up.</summary>
    ChartTopTriangleUp = 69,
    /// <summary>The symbol of a triangle pointing down.</summary>
    ChartTopTriangleDown = 70,
    /// <summary>The symbol of a sphere.</summary>
    ChartTopSphere = 71,
    /// <summary>The symbol of two spheres.</summary>
    ChartTopTwoSpheres = 72,
    /// <summary>The symbol of a can.</summary>
    ChartTopCan = 73,
    /// <summary>The symbol of an X.</summary>
    ChartTopX = 74,
    /// <summary>The symbol of an upright cross.</summary>
    ChartTopCross = 75,
    /// <summary>The symbol of two cones point to point.</summary>
    ChartTopConesPoint = 76,
    /// <summary>The symbol of two cones base to base.</summary>
    ChartTopConesBase = 77,
    /// <summary>The symbol of a diamond.</summary>
    ChartTopDiamond = 78,
    /// <summary>The symbol of a square.</summary>
    ChartTopSquare = 79,
    /// <summary>The symbol of two cones pointing up.</summary>
    ChartTopConesUp = 80,
    /// <summary>The symbol of two cones pointing down.</summary>
    ChartTopConesDown = 81,
    /// <summary>The symbol of a board.</summary>
    ChartTopBoard = 82,
    /// <summary>The symbol of the flare of a white or yellow light.</summary>
    ChartFlareWhite = 83,
    /// <summary>The symbol of the flare of a red light.</summary>
    ChartFlareRed = 84,
    /// <summary>The symbol of the flare of a green light.</summary>
    ChartFlareGreen = 85,
    /// <summary>The symbol of the flare of a light of another colour.</summary>
    ChartFlareOther = 86,
    /// <summary>The symbol of a wreck that is deep or called not dangerous.</summary>
    ChartWreckDeep = 87,
    /// <summary>The symbol of a deep rock.</summary>
    ChartRockDeep = 88,
    /// <summary>The symbol of a deep obstruction.</summary>
    ChartObstructionDeep = 89,
    /// <summary>The symbol of a wreck that shows.</summary>
    ChartWreckShowing = 90,
    /// <summary>The symbol of a rock awash.</summary>
    ChartRockAwash = 91,
    /// <summary>The symbol of a rock that covers and uncovers.</summary>
    ChartRockCovers = 92,
    /// <summary>The symbol of a rock that is dry.</summary>
    ChartRockDry = 93,
    /// <summary>The symbol of an obstruction that covers and uncovers.</summary>
    ChartObstructionCovers = 94,
    /// <summary>The symbol of an obstruction that is dry.</summary>
    ChartObstructionDry = 95,
    /// <summary>The symbol of a dangerous wreck.</summary>
    ChartWreckDanger = 96,
    /// <summary>The symbol of a dangerous rock.</summary>
    ChartRockDanger = 97,
    /// <summary>The symbol of a dangerous obstruction.</summary>
    ChartObstructionDanger = 98,

    // The figures of depths, in Fill, which is white and tinted by the quad. A
    // digit is a square of its font size and 4 px.

    /// <summary>The digit 0 of a depth.</summary>
    ChartDigit0 = 99,
    /// <summary>The digit 1 of a depth.</summary>
    ChartDigit1 = 100,
    /// <summary>The digit 2 of a depth.</summary>
    ChartDigit2 = 101,
    /// <summary>The digit 3 of a depth.</summary>
    ChartDigit3 = 102,
    /// <summary>The digit 4 of a depth.</summary>
    ChartDigit4 = 103,
    /// <summary>The digit 5 of a depth.</summary>
    ChartDigit5 = 104,
    /// <summary>The digit 6 of a depth.</summary>
    ChartDigit6 = 105,
    /// <summary>The digit 7 of a depth.</summary>
    ChartDigit7 = 106,
    /// <summary>The digit 8 of a depth.</summary>
    ChartDigit8 = 107,
    /// <summary>The digit 9 of a depth.</summary>
    ChartDigit9 = 108,
    /// <summary>The decimal point of a depth, at the foot of the
    /// digits.</summary>
    ChartPoint = 109,
    /// <summary>The line under a drying height, the width of the box, which the
    /// quad stretches.</summary>
    ChartDryLine = 110,

    // The rings round the depth over a hazard: an oval of the box less 6 px,
    // 16 px high, filled with Fill and dotted in Stroke, a wreck's with a
    // stroke left and right, a rock's above and below.

    /// <summary>The ring of a wreck.</summary>
    ChartWreckDepth = 111,
    /// <summary>The ring of a rock.</summary>
    ChartRockDepth = 112,
    /// <summary>The ring of an obstruction.</summary>
    ChartObstructionDepth = 113,
    /// <summary>The oval under the depth of a hazard's area, which has an edge
    /// of its own.</summary>
    ChartAreaDepth = 114,
}

/// <summary>The looks a shape comes in: <see cref="SpriteShape.Chevron"/>'s
/// two (an AIS target's and the own boat's), and an AtoN's real or virtual
/// outline.</summary>
public enum SpriteVariant
{
    /// <summary>An AIS target: thin translucent outline, fill at 0.9. The
    /// default look of every other shape (a real AtoN among them).</summary>
    Target = 0,
    /// <summary>The own boat: white outline, wider halo, fill at 1.</summary>
    Own = 1,
    /// <summary>A virtual AtoN (no physical mark in the water): the outline
    /// dashed 4 2.</summary>
    Virtual = 2,
}

/// <summary>The ship-type glyph on a chevron, from
/// <see cref="Utilities.AisPalette.ShipTypeCategory"/>.</summary>
public enum ShipCategory
{
    None = 0,
    /// <summary>A diamond.</summary>
    Sail = 1,
    /// <summary>Crossed nets.</summary>
    Fish = 2,
    /// <summary>A solid dot.</summary>
    Commercial = 3,
    /// <summary>A plus.</summary>
    Service = 4,
}

/// <summary>How the colours of a chart symbol lie in it.</summary>
public enum SpritePattern
{
    /// <summary>Bands on top of each other, the first colour uppermost; with one
    /// colour, that colour.</summary>
    Horizontal = 0,
    /// <summary>Upright stripes.</summary>
    Vertical = 1,
    /// <summary>Two halves split by a diagonal.</summary>
    Diagonal = 2,
    /// <summary>Two by two squares of the first two colours.</summary>
    Squares = 3,
    /// <summary>The second colour inside a border of the first.</summary>
    Border = 4,
    /// <summary>Squares of the second and third colour inside a border of the
    /// first.</summary>
    BorderedSquares = 5,
}

/// <summary>One sprite to rasterise. Colours are straight alpha.</summary>
public readonly record struct SpriteSpec(SpriteShape Shape, double SizePx, double StrokePx, Rgba Fill, Rgba Stroke,
    SpriteVariant Variant = SpriteVariant.Target, ShipCategory Category = ShipCategory.None,
    Rgba Fill2 = default, Rgba Fill3 = default, SpritePattern Pattern = default)
{
    /// <summary>Doubles per sprite in the <c>buildSprites</c> spec array:
    /// shape, size, stroke, fill word, stroke word, variant, category, the
    /// second and third fill words and the pattern.</summary>
    public const int Stride = 10;
}

/// <summary>
/// The sprites the layers draw (markers, vessel chevrons, dots, AtoN and
/// marine POI symbols), rasterised into one texture. C# sizes each
/// (<see cref="SizePx"/>) and places it (<see cref="ShelfPacker"/>); the
/// renderer draws it there. Labels are not here: they live in the
/// <see cref="GlyphAtlas"/>, which evicts strings one at a time.
///
/// <para><b>Room.</b> A new sprite is drawn into the texture's free room; the
/// ones there stay where they are. With no room left the texture is built
/// again, whole, with room to spare. It is at most 4096 px a side (less
/// where the GPU's textures are smaller); a sprite that does not fit has an
/// empty rect and is not drawn.</para>
///
/// <para><b>Themes.</b> A whole build leaves out the sprites nobody asked
/// for or read since the theme changed (<see cref="ThemeChanged"/>): the
/// ones in another theme's colours. One that is asked for or read again
/// comes back in the next frame, under the same index.</para>
///
/// <para><b>Lifecycle.</b> The texture is built whole for a new device pixel
/// ratio (<see cref="MapCamera.PixelRatioVersion"/>) and after a context
/// restore (<see cref="Invalidate"/>) too. <see cref="Version"/> counts
/// builds and additions; a layer that wrote atlas rects into its records
/// rewrites them when it sees a new version.</para>
/// </summary>
public sealed class SpriteAtlas
{
    /// <summary>The <c>buildSprites</c> layout array starts with the sheet's
    /// size and the extent drawn of a new one ([sheetW, sheetH, drawnW,
    /// drawnH]); <c>[x, y, w, h]</c> per sprite follow, in device px.</summary>
    internal const int LayoutHeader = 4;
    private const int RectStride = 4;
    // The sheet's least side, where the GPU allows it.
    private const int MinSheetPx = 256;

    // The texture the renderer holds: its size and its free room.
    private readonly record struct Sheet(int Width, int Height, ShelfPacker.Cursor End);

    private enum Place : byte
    {
        /// <summary>To be drawn into the texture.</summary>
        Wanted,
        /// <summary>In the texture, or left out of it for want of room (its
        /// rect is empty).</summary>
        Drawn,
        /// <summary>Left out as another theme's.</summary>
        Dropped,
    }

    private struct Entry
    {
        public SpriteSpec Spec;
        public AtlasRect Rect;
        public Place Place;
        // The theme it was last asked for or read in.
        public int Theme;
    }

    private Entry[] _entries = new Entry[32];
    private int _count;
    private readonly Dictionary<SpriteSpec, int> _index = [];
    private double[] _specs = [];
    private double[] _layout = [];
    private int[] _sizes = [];
    private long[] _order = [];
    private Sheet? _sheet;
    private int[] _sent = [];
    private long _builtForPixelRatioVersion = -1;
    private bool _wanted;
    private bool _invalid = true;
    private int _theme;
    // The layers have read their rects since the theme changed: a sprite
    // that has not been read is another theme's.
    private bool _settled = true;

    /// <summary>Builds and additions done; a new value means every rect may
    /// have moved.</summary>
    public long Version { get; private set; }

    internal int SpriteCount => _count;

    /// <summary>Places the sprites; tests put a smaller atlas here.</summary>
    internal ShelfPacker.Packing Pack { get; set; } = ShelfPacker.Pack;

    /// <summary>The index of a sprite, for good; it is drawn into the
    /// atlas in the next frame when it is not there.</summary>
    public int Sprite(in SpriteSpec spec)
    {
        if (!_index.TryGetValue(spec, out int index))
        {
            index = _count++;
            if (index == _entries.Length) Array.Resize(ref _entries, 2 * index);
            _entries[index].Spec = spec;
            _index.Add(spec, index);
            _wanted = true;
        }
        Use(ref _entries[index]);
        return index;
    }

    /// <summary>Where sprite <paramref name="index"/> is, empty before it
    /// was drawn or when it did not fit.</summary>
    public AtlasRect SpriteRect(int index)
    {
        if ((uint)index >= (uint)_count) return default;
        ref var entry = ref _entries[index];
        Use(ref entry);
        return entry.Rect;
    }

    /// <summary>Whether sprite <paramref name="index"/> is in the texture,
    /// asked without wanting to draw it.</summary>
    public bool Holds(int index) => (uint)index < (uint)_count && !_entries[index].Rect.IsEmpty;

    private void Use(ref Entry entry)
    {
        entry.Theme = _theme;
        if (entry.Place != Place.Dropped) return;
        entry.Place = Place.Wanted;
        _wanted = true;
    }

    /// <summary>The theme changed: the sprites not asked for or read from
    /// here on go with the next whole build.</summary>
    public void ThemeChanged()
    {
        _theme++;
        _settled = false;
    }

    /// <summary>Forces a whole build (the context was restored and the atlas
    /// texture is gone).</summary>
    public void Invalidate() => _invalid = true;

    /// <summary>Whether the next <see cref="EnsureBuilt"/> has something to do.</summary>
    public bool NeedsBuild(long pixelRatioVersion) =>
        _wanted || _invalid || pixelRatioVersion != _builtForPixelRatioVersion;

    /// <summary>Brings the texture up to date through the bridge; returns
    /// whether it had to. With no sprite nothing crosses to the renderer.</summary>
    public bool EnsureBuilt(IGlBridge bridge, double devicePixelRatio, long pixelRatioVersion)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        if (!NeedsBuild(pixelRatioVersion)) return false;
        bool complete = true;
        if (_invalid || pixelRatioVersion != _builtForPixelRatioVersion
            || !Send(bridge, devicePixelRatio, whole: false, out _))
        {
            // Until the renderer has taken it: a build that throws is tried
            // again on the next frame, with the old rects.
            _invalid = true;
            Send(bridge, devicePixelRatio, whole: true, out complete);
        }
        _wanted = false;
        // A sprite was left out for want of room while the last theme's were
        // still in: the next frame's build is without them.
        _invalid = !complete && !_settled;
        _settled = true;
        _builtForPixelRatioVersion = pixelRatioVersion;
        Version++;
        return true;
    }

    /// <summary>The device px side of a sprite's square at the ratio: its size
    /// and stroke, a pixel on each side, and the room of its shadow or
    /// glow.</summary>
    internal static int SizePx(in SpriteSpec spec, double devicePixelRatio) =>
        (int)Math.Ceiling((spec.SizePx + spec.StrokePx + 2 + 2 * MarginPx(spec.Shape)) * devicePixelRatio);

    // CSS px a shape's glow or shadow reaches past its box on each side: the
    // beacon's 6 px red drop shadow, the cross's 4 px shadow, the shadow
    // or glow of an annotation's symbol (glAnnotationSprites.js).
    private static int MarginPx(SpriteShape shape) => shape switch
    {
        SpriteShape.Beacon or SpriteShape.SartBeacon or SpriteShape.MobBeacon or SpriteShape.EpirbBeacon => 8,
        SpriteShape.SearchPin => 8,
        SpriteShape.Cross or SpriteShape.NotePin or SpriteShape.RegionHazard => 4,
        _ => 0,
    };

    // The first of min, 2 min, 4 min, ... that is at least `value`, at most `max`.
    private static int PowerOfTwo(double value, int min, int max)
    {
        int side = min;
        while (side < value && side < max) side *= 2;
        return Math.Min(side, max);
    }

    // Places the sprites in a new sheet, only as much of it drawn as they
    // need, with free room for more: sides that are powers of two (but for the
    // GPU's limit) holding twice the sprites' area and a shelf below the last.
    private Sheet PackNewSheet(ReadOnlySpan<int> sizes, Span<double> layout, int maxSize)
    {
        double area = 0;
        int tallest = 0;
        for (int i = 0; i < sizes.Length; i += 2)
        {
            area += (double)sizes[i] * sizes[i + 1];
            tallest = Math.Max(tallest, sizes[i + 1]);
        }
        int width = PowerOfTwo(Math.Max(Math.Sqrt(2 * area), tallest + 2 * ShelfPacker.Padding),
            Math.Min(MinSheetPx, maxSize), maxSize);
        var packed = Pack(sizes, layout[LayoutHeader..], width, maxSize, ShelfPacker.Cursor.Start, _order);
        int height = PowerOfTwo(packed.Height + tallest, width, maxSize);
        (layout[0], layout[1], layout[2], layout[3]) = (width, height, Math.Max(1, packed.Width), packed.Height);
        return new Sheet(width, height, packed.End);
    }

    // Places the wanted sprites in the free room of the sheet and has the
    // renderer draw them, or (whole) every sprite of this theme into a new
    // sheet. False when there was no room for the wanted ones (or no
    // texture), and nothing was drawn; `complete`: every sprite sent fitted.
    private bool Send(IGlBridge bridge, double devicePixelRatio, bool whole, out bool complete)
    {
        complete = true;
        if (_sent.Length < _entries.Length)
        {
            _sent = new int[_entries.Length];
            _specs = new double[_entries.Length * SpriteSpec.Stride];
            _layout = new double[LayoutHeader + _entries.Length * RectStride];
            _sizes = new int[_entries.Length * 2];
            _order = new long[_entries.Length];
        }
        int count = 0;
        for (int i = 0; i < _count; i++)
        {
            ref readonly var entry = ref _entries[i];
            if (whole ? _settled && entry.Theme != _theme && entry.Place != Place.Wanted : entry.Place != Place.Wanted) continue;
            var s = entry.Spec;
            var d = _specs.AsSpan(count * SpriteSpec.Stride, SpriteSpec.Stride);
            d[0] = (int)s.Shape;
            d[1] = s.SizePx;
            d[2] = s.StrokePx;
            d[3] = s.Fill.Packed;
            d[4] = s.Stroke.Packed;
            d[5] = (int)s.Variant;
            d[6] = (int)s.Category;
            d[7] = s.Fill2.Packed;
            d[8] = s.Fill3.Packed;
            d[9] = (int)s.Pattern;
            _sizes[2 * count] = _sizes[2 * count + 1] = SizePx(s, devicePixelRatio);
            _sent[count++] = i;
        }
        var layout = _layout.AsSpan(0, LayoutHeader + count * RectStride);
        layout.Clear();
        if (count > 0)
        {
            var sizes = _sizes.AsSpan(0, 2 * count);
            Sheet next;
            if (whole)
            {
                next = PackNewSheet(sizes, layout, bridge.MaxAtlasSize());
            }
            else
            {
                if (_sheet is not { } sheet) return false;
                var packed = Pack(sizes, layout[LayoutHeader..], sheet.Width, sheet.Height, sheet.End, _order);
                if (packed.Dropped > 0) return false;
                (layout[0], layout[1]) = (sheet.Width, sheet.Height);
                next = sheet with { End = packed.End };
            }
            // Kept only once the renderer has drawn it: a build that throws
            // leaves the free room as it was.
            if (bridge.BuildSprites(devicePixelRatio, whole, _specs.AsSpan(0, count * SpriteSpec.Stride), layout))
            {
                _sheet = next;
            }
            else
            {
                // No texture to add to, or no context to make one in.
                if (!whole) return false;
                layout.Clear();
                _sheet = null;
            }
        }

        if (whole)
        {
            for (int i = 0; i < _count; i++) (_entries[i].Rect, _entries[i].Place) = (default, Place.Dropped);
        }
        double atlasW = layout[0], atlasH = layout[1];
        double dpr = devicePixelRatio > 0 ? devicePixelRatio : 1;
        for (int k = 0; k < count; k++)
        {
            var r = layout.Slice(LayoutHeader + k * RectStride, RectStride);
            double x = r[0], y = r[1], w = r[2], h = r[3];
            bool fits = atlasW > 0 && atlasH > 0 && w > 0 && h > 0;
            complete &= fits;
            ref var entry = ref _entries[_sent[k]];
            entry.Place = Place.Drawn;
            entry.Rect = fits
                ? new AtlasRect((float)(x / atlasW), (float)(y / atlasH),
                    (float)((x + w) / atlasW), (float)((y + h) / atlasH), (float)(w / dpr), (float)(h / dpr))
                : default;
        }
        return true;
    }
}
