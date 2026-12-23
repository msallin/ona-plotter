using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Engine.Render;

/// <summary>Shapes the renderer rasterises into the atlas (<c>glAtlas.js</c>
/// draws each with Canvas 2D at the device pixel ratio, synchronously).
/// When adding a shape: add it here, then its drawing in <c>glAtlas.js</c>
/// <c>drawSprite</c>.</summary>
public enum SpriteShape
{
    /// <summary>A disc of diameter <see cref="SpriteSpec.SizePx"/> with a
    /// stroke centred on its edge: Leaflet's <c>circleMarker</c> with
    /// <c>radius = SizePx / 2</c> and <c>weight = StrokePx</c>.</summary>
    Circle = 0,
    /// <summary>A vessel outline pointing up, <see cref="SpriteSpec.SizePx"/> long.</summary>
    Vessel = 1,
    /// <summary>The vessel chevron of <c>boatIcons.js</c> <c>makeBoatSvg</c>,
    /// pointing up in a <see cref="SpriteSpec.SizePx"/> square: the polygon
    /// <c>0,-(h-2) h-6,h-4 0,h-8 -(h-6),h-4</c> (h = size / 2) over a dark
    /// halo, filled with <see cref="SpriteSpec.Fill"/>, outlined and faded by
    /// <see cref="SpriteSpec.Variant"/>, with the ship-type glyph of
    /// <see cref="SpriteSpec.Category"/>. <see cref="SpriteSpec.StrokePx"/>
    /// and <see cref="SpriteSpec.Stroke"/> are not used: the outline is the
    /// variant's.</summary>
    Chevron = 2,
    /// <summary>The radar (ARPA) target of <c>boatIcons.js</c>
    /// <c>makeRadarSvg</c> in a <see cref="SpriteSpec.SizePx"/> square: an
    /// open triangle <c>0,-(h-3) h-4,h-5 -(h-4),h-5</c> stroked in
    /// <see cref="SpriteSpec.Fill"/> over a dark halo, with a centre dot.</summary>
    RadarTarget = 3,
    /// <summary>The distress-beacon bullseye of <c>aisLayer.js</c>
    /// <c>getSartIcon</c> (two red rings with a red glow), 44 px across and
    /// fixed in colour; this one carries no category text. Its siblings
    /// below add the category inside.</summary>
    Beacon = 4,
    /// <summary><see cref="Beacon"/> reading "SART".</summary>
    SartBeacon = 5,
    /// <summary><see cref="Beacon"/> reading "MOB".</summary>
    MobBeacon = 6,
    /// <summary><see cref="Beacon"/> reading "EPIRB".</summary>
    EpirbBeacon = 7,
    /// <summary>The "×" of a closest-approach point (<c>aisLayer.js</c>
    /// <c>setCpaX</c>, the bold 22 px glyph of <c>.cpa-x</c> with its dark
    /// text shadow) in <see cref="SpriteSpec.Fill"/>, in a
    /// <see cref="SpriteSpec.SizePx"/> square.</summary>
    Cross = 8,

    // The aids to navigation of atonLayer.js buildAtonSvg, each its fixed
    // IALA Region A colours in its 28 px box (SpriteSpec.SizePx 28); Fill
    // and Stroke are not used. SpriteVariant.Virtual dashes the outline.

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
    /// <summary>Isolated danger: a black disc with a red band and "!".</summary>
    AtonIsolatedDanger = 15,
    /// <summary>Safe water: a white disc with a red vertical stripe.</summary>
    AtonSafeWater = 16,
    /// <summary>Special mark: a yellow disc with a black "X".</summary>
    AtonSpecial = 17,
    /// <summary>An AIS base station: a blue box with its antenna.</summary>
    AtonBaseStation = 18,
    /// <summary>An AtoN whose type is not known: a grey diamond.</summary>
    AtonUnknown = 19,

    // The marine points of interest of marinePoiLayer.js buildMarinePoiSvg,
    // in their category colours with a white edge; SpriteSpec.SizePx is the
    // SVG's own box (28, 26 or 22 px). Fill and Stroke are not used.

    /// <summary>Marine fuel: a blue disc reading "F" (28 px).</summary>
    PoiFuel = 20,
    /// <summary>Marina: a purple disc reading "M" (28 px).</summary>
    PoiMarina = 21,
    /// <summary>Harbour: a dark blue disc reading "H" (28 px).</summary>
    PoiHarbour = 22,
    /// <summary>Mooring: a green ball with its riser (22 px).</summary>
    PoiMooring = 23,
    /// <summary>Slipway: a brown triangle reading "S" (26 px).</summary>
    PoiSlipway = 24,
    /// <summary>Pier: a grey bar reading "P" (26 px).</summary>
    PoiPier = 25,
    /// <summary>Chandlery: a pink disc reading "C" (26 px).</summary>
    PoiChandlery = 26,
    /// <summary>Drinking water: a cyan disc reading "W" (22 px).</summary>
    PoiDrinkingWater = 27,
    /// <summary>Pump-out: a grey disc reading "PO" (22 px).</summary>
    PoiPumpOut = 28,

    /// <summary>The own boat without a true direction (<c>boatIcons.js</c>
    /// <c>makeOwnNoHeadingSvg</c>): a ring of radius <c>size / 2 - 6</c> over
    /// a dark halo, stroked white then in <see cref="SpriteSpec.Fill"/>, with
    /// a centre dot in the fill outlined white, in a
    /// <see cref="SpriteSpec.SizePx"/> square. It has no bow, so it is never
    /// turned. <see cref="SpriteSpec.StrokePx"/> and
    /// <see cref="SpriteSpec.Stroke"/> are not used.</summary>
    OwnRing = 29,

    // The annotations' symbols (glAnnotationSprites.js).

    /// <summary>A note's pin (<c>noteLayer.js</c> <c>makeNoteIcon</c>): a
    /// 22 x 28 px card with a tail in <see cref="SpriteSpec.Fill"/>, edged
    /// in <see cref="SpriteSpec.Stroke"/>, centred in a 28 px box
    /// (<see cref="SpriteSpec.SizePx"/> 28) with its tip at the bottom.</summary>
    NotePin = 30,
    /// <summary>A hazard region's warning glyph
    /// (<c>.region-hazard-glyph</c>): a red disc with a triangle, 24 px, in
    /// its own colours.</summary>
    RegionHazard = 31,
    /// <summary>The place-search pin (<c>.search-pin-dot</c>): a 14 px dot
    /// edged in <see cref="SpriteSpec.Stroke"/> in a light blue halo.</summary>
    SearchPin = 32,
}

/// <summary>The looks a shape comes in: <see cref="SpriteShape.Chevron"/>'s
/// two (<c>makeBoatSvg</c>'s <c>isOwn</c>), and an AtoN's real or virtual
/// outline.</summary>
public enum SpriteVariant
{
    /// <summary>An AIS target: thin translucent outline, fill at 0.9. The
    /// default look of every other shape (a real AtoN among them).</summary>
    Target = 0,
    /// <summary>The own boat: white outline, wider halo, fill at 1.</summary>
    Own = 1,
    /// <summary>A virtual AtoN (no physical mark in the water): the outline
    /// dashed 4 2, as <c>atonLayer.js</c> draws it.</summary>
    Virtual = 2,
}

/// <summary>The ship-type glyph on a chevron (<c>boatIcons.js</c>
/// <c>shipTypeGlyph</c>), from <see cref="Utilities.AisPalette.ShipTypeCategory"/>.</summary>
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

/// <summary>One sprite to rasterise. Colours are straight alpha.</summary>
public readonly record struct SpriteSpec(SpriteShape Shape, double SizePx, double StrokePx, Rgba Fill, Rgba Stroke,
    SpriteVariant Variant = SpriteVariant.Target, ShipCategory Category = ShipCategory.None)
{
    /// <summary>Doubles per sprite in the <c>buildSprites</c> spec array:
    /// shape, size, stroke, fill word, stroke word, variant, category.</summary>
    public const int Stride = 7;

    /// <summary>The glyph for an <see cref="Utilities.AisPalette.ShipTypeCategory"/>
    /// answer ("sail", "fish", "commercial", "service", or null).</summary>
    public static ShipCategory CategoryOf(string? aisCategory) => aisCategory switch
    {
        "sail" => ShipCategory.Sail,
        "fish" => ShipCategory.Fish,
        "commercial" => ShipCategory.Commercial,
        "service" => ShipCategory.Service,
        _ => ShipCategory.None,
    };
}

/// <summary>
/// The sprites the layers draw (markers, vessel chevrons, dots, AtoN and
/// marine POI symbols), rasterised into one texture by the renderer, and
/// where each landed. Labels are not here: they live in the
/// <see cref="GlyphAtlas"/>, which evicts strings one at a time.
///
/// <para><b>Room.</b> A new sprite is drawn into the texture's free room; the
/// ones there stay where they are. With no room left the texture is built
/// again, whole, with room to spare. It is at most 4096 px a side (less
/// where the GPU's textures are smaller); a sprite that does not fit comes
/// back empty and is not drawn.</para>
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
    // Rects come back as [atlasWidth, atlasHeight, then x, y, w, h per
    // sprite] in device px.
    private const int RectHeader = 2;
    private const int RectStride = 4;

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
    private double[] _rects = [];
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

    // Has the renderer draw the wanted sprites into the free room, or (whole)
    // every sprite of this theme into a new texture. False when there was no
    // room for the wanted ones, and nothing was drawn; `complete`: every
    // sprite sent fitted.
    private bool Send(IGlBridge bridge, double devicePixelRatio, bool whole, out bool complete)
    {
        complete = true;
        if (_sent.Length < _entries.Length)
        {
            _sent = new int[_entries.Length];
            _specs = new double[_entries.Length * SpriteSpec.Stride];
            _rects = new double[RectHeader + _entries.Length * RectStride];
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
            _sent[count++] = i;
        }
        var rects = _rects.AsSpan(0, RectHeader + count * RectStride);
        rects.Clear();
        if (count > 0 && !bridge.BuildSprites(devicePixelRatio, whole, _specs.AsSpan(0, count * SpriteSpec.Stride), rects) && !whole)
            return false;

        if (whole)
        {
            for (int i = 0; i < _count; i++) (_entries[i].Rect, _entries[i].Place) = (default, Place.Dropped);
        }
        double atlasW = rects[0], atlasH = rects[1];
        double dpr = devicePixelRatio > 0 ? devicePixelRatio : 1;
        for (int k = 0; k < count; k++)
        {
            var r = rects.Slice(RectHeader + k * RectStride, RectStride);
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
