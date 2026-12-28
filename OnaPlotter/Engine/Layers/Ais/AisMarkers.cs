using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>
/// The AIS targets' symbols in <see cref="SceneSlot.Icons"/>: three quad batches, bottom to top,
/// <list type="number">
/// <item><see cref="Crosses"/>: the "×" at each closest-approach point, red
/// for an alarm overlay, amber for a warning;</item>
/// <item><see cref="Markers"/>: the vessel chevrons (in the tone's colour,
/// with the ship-type glyph) and radar triangles, turned by their course
/// with the map, faded by staleness;</item>
/// <item><see cref="Animated"/>: what moves by itself, the distress
/// beacons' pulsing bullseyes and the CPA-alarm pulse rings
/// (<see cref="AisPulse"/>), the rings over their markers as the CSS
/// <c>::after</c> ring is; only those in view are written. Under <see cref="ReducedMotion"/> they hold
/// still and are written only when they change.</item>
/// </list>
/// <para><b>World copies.</b> Each target is a feature of its own: its
/// marker sits in the copy the camera shows (<see cref="WorldWrap.NearView"/>),
/// recorded in <see cref="Drawn"/> for the lines that start at it, and its
/// crosses follow it (<see cref="WorldWrap.Continue"/>). The batches are
/// written relative to the layer's origin near the camera
/// (<see cref="CameraOrigin"/>), so a marker stays exact at any zoom.</para>
/// <para><b>Sprites.</b> A marker's sprite is added to the atlas when first
/// needed, which builds it in the next frame's Layers phase; until then
/// the target keeps the sprite it had, so a target turning red never
/// blinks out. The fixed set (every tone a CPA alarm or a buddy gives a
/// glyph, the beacons, the crosses, the ring) is added up front.</para>
/// <para><b>Costs.</b> <see cref="Write"/> walks the slots once and rewrites
/// the three batches (the scene drops any whose data did not change);
/// <see cref="WriteAnimated"/> rewrites only the animated targets. Both
/// allocate nothing once the arrays have grown to the fleet.</para>
/// </summary>
internal sealed class AisMarkers
{
    public const int CrossOrder = 0;
    public const int MarkerOrder = 1;
    public const int AnimatedOrder = 2;

    /// <summary>The cross's box, CSS px.</summary>
    public const float CrossPx = 18;

    // The arms of the crosses: an alarm's is clearly bolder than a warning's,
    // which tells them apart without their colours.
    public const float AlarmCrossStrokePx = 4.5f;
    public const float WarnCrossStrokePx = 2;

    /// <summary>The ring at rest: a 10 px circle with a 2 px border, so 12 px
    /// at the stroke's centre; it is rasterised at its widest and drawn
    /// scaled down.</summary>
    public const float RingDiameterPx = 12;
    public const float RingBorderPx = 2;

    private static SpriteSpec RingSprite(Rgba border) => new(SpriteShape.Circle, RingDiameterPx * AisPulse.RingMaxScale,
        RingBorderPx * AisPulse.RingMaxScale, Rgba.Transparent, border);

    private enum Motion : byte { Beacon, Ring }

    private readonly SceneBuffers _scene;
    private readonly SpriteAtlas _atlas;

    // Per slot, for the vessel of _generation[slot].
    private int[] _generation = [];
    private WorldPoint[] _drawn = [];
    private DrawnCopies _copies;
    private int[] _sprite = [];
    // The sprite the last write drew for the slot, -1 for none.
    private int[] _shown = [];
    private float[] _iconPx = [];
    private bool[] _beacon = [];

    // The animated targets, beacons first, then rings; the rings' slots
    // gathered while the beacons are listed.
    private (int Slot, Motion Motion)[] _animated = [];
    private int[] _rings = [];
    private int _animatedCount;
    // The origin of the last Write.
    private WorldPoint _origin;

    private float[] _markerRecords = [];
    private float[] _crossRecords = [];
    private float[] _animatedRecords = [];

    private int _alarmCross;
    private int _warnCross;
    private int _ring;
    private bool _reducedMotion;
    // Under reduced motion: the still pictures need writing.
    private bool _stillStale;

    public AisMarkers(SceneBuffers scene, SpriteAtlas atlas)
    {
        _scene = scene;
        _atlas = atlas;
        Crosses = scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
        Markers = scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
        Animated = scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
    }

    public BatchHandle Crosses { get; }
    public BatchHandle Markers { get; }
    public BatchHandle Animated { get; }

    /// <summary>The helm asked for less motion: the beacons and rings hold
    /// still (<see cref="AisPulse.StillRingScale"/>), and nothing asks for
    /// frames to animate them.</summary>
    public bool ReducedMotion
    {
        get => _reducedMotion;
        set
        {
            if (_reducedMotion == value) return;
            _reducedMotion = value;
            _stillStale = true;
        }
    }

    /// <summary>Where each live target's marker is drawn, its world copy
    /// included, as of the last <see cref="Write"/>.</summary>
    public ReadOnlySpan<WorldPoint> Drawn => _drawn;

    /// <summary>The generation of the vessel each slot's
    /// <see cref="Drawn"/> entry is for: a slot whose vessel is newer has
    /// nothing on screen yet.</summary>
    public ReadOnlySpan<int> Generations => _generation;

    /// <summary>
    /// Adds the fixed sprites in <paramref name="colors"/> (after a theme
    /// change, the new colours'): the crosses, the ring, the beacons and
    /// every glyph in the alarm and buddy tones, so the sprite a target
    /// takes when it turns red is in the atlas already.
    /// </summary>
    public void AddFixedSprites(AisColors colors)
    {
        _alarmCross = _atlas.Sprite(Cross(colors.AlarmCross, AlarmCrossStrokePx));
        _warnCross = _atlas.Sprite(Cross(colors.WarnLine, WarnCrossStrokePx));
        _ring = _atlas.Sprite(RingSprite(colors.PulseRing));
        foreach (var shape in (ReadOnlySpan<SpriteShape>)
            [SpriteShape.SartBeacon, SpriteShape.MobBeacon, SpriteShape.EpirbBeacon])
            _atlas.Sprite(BeaconSprite(shape));
        for (var c = ShipCategory.None; c <= ShipCategory.Service; c++)
        {
            _atlas.Sprite(Chevron(colors.Danger, c));
            _atlas.Sprite(Chevron(colors.Buddy, c));
        }
        _atlas.Sprite(RadarTarget(colors.Danger));
        _atlas.Sprite(RadarTarget(colors.Radar));
    }

    /// <summary>Whether the camera shows a drawn target in another world
    /// copy than the one it was written in. Looks at the targets only when
    /// one may be (<see cref="DrawnCopies"/>).</summary>
    public bool CopiesMoved(AisScene scene, MapCamera camera)
    {
        if (!_copies.MayMove(camera)) return false;
        var positions = scene.Positions;
        int slots = Math.Min(scene.SlotCount, _generation.Length);
        for (int slot = 0; slot < slots; slot++)
        {
            if (!scene.IsLive(slot) || _generation[slot] != scene.Generation(slot)) continue;
            if (WorldWrap.NearView(positions[slot], camera).X != _drawn[slot].X) return true;
        }
        return false;
    }

    /// <summary>
    /// Writes the markers and crosses of every live target and lists the
    /// animated ones, for <paramref name="camera"/>'s world copies, relative
    /// to <paramref name="origin"/>.
    /// </summary>
    public void Write(AisScene scene, AisColors colors, MapCamera camera, WorldPoint origin)
    {
        _origin = origin;
        int slots = scene.SlotCount;
        EnsureSlots(slots);
        var positions = scene.Positions;
        var rotations = scene.Rotations;
        var tones = scene.MarkerTones;
        var opacities = scene.Opacities;
        var pulses = scene.Pulses;
        var overlays = scene.CpaOverlays;
        var cpaPoints = scene.CpaPoints;
        var hasOwnCpa = scene.HasOwnCpaPoint;
        var ownCpaPoints = scene.OwnCpaPoints;

        int markers = 0, crosses = 0, rings = 0;
        _animatedCount = 0;
        _copies.Clear();
        for (int slot = 0; slot < slots; slot++)
        {
            if (!scene.IsLive(slot)) continue;
            int generation = scene.Generation(slot);
            if (_generation[slot] != generation)
            {
                _generation[slot] = generation;
                _sprite[slot] = -1;
            }
            var drawn = WorldWrap.NearView(positions[slot], camera);
            _drawn[slot] = drawn;
            _copies.Add(drawn.X);

            var identity = scene.Static(slot);
            bool beacon = identity.IsBeacon;
            _beacon[slot] = beacon;
            _iconPx[slot] = AisSymbols.IconPx(identity);
            var spec = beacon ? BeaconSprite(BeaconShape(identity.Beacon))
                : identity.Radar ? RadarTarget(colors.Tone(tones[slot], identity.ShipColor))
                : Chevron(colors.Tone(tones[slot], identity.ShipColor), identity.GlyphCategory);
            int sprite = _shown[slot] = Choose(slot, _atlas.Sprite(spec));

            if (beacon && sprite >= 0) Add(ref _animated, ref _animatedCount, (slot, Motion.Beacon));
            if (pulses[slot]) Add(ref _rings, ref rings, slot);
            if (!beacon && sprite >= 0)
            {
                var rect = _atlas.SpriteRect(sprite);
                double rotation = rotations[slot];
                QuadRecord.WriteSprite(Grow(ref _markerRecords, markers), (float)(drawn.X - _origin.X),
                    (float)(drawn.Y - _origin.Y), rect, 0, 0, double.IsNaN(rotation) ? 0 : (float)rotation,
                    northUp: true, Rgba.White.WithOpacity(opacities[slot]));
                markers++;
            }

            if (overlays[slot] == AisCpaOverlay.None) continue;
            var crossRect = _atlas.SpriteRect(overlays[slot] == AisCpaOverlay.Alarm ? _alarmCross : _warnCross);
            if (crossRect.IsEmpty) continue;
            WriteCross(ref crosses, Near(cpaPoints[slot], drawn), crossRect);
            if (hasOwnCpa[slot]) WriteCross(ref crosses, Near(ownCpaPoints[slot], drawn), crossRect);
        }

        // Beacons first, then rings, so a ring draws over its bullseye.
        for (int i = 0; i < rings; i++) Add(ref _animated, ref _animatedCount, (_rings[i], Motion.Ring));

        _scene.SetOrRemove(Markers, _origin, _markerRecords.AsSpan(0, markers * QuadRecord.Floats), MarkerOrder);
        _scene.SetOrRemove(Crosses, _origin, _crossRecords.AsSpan(0, crosses * QuadRecord.Floats), CrossOrder);
        if (_animatedCount == 0) _scene.Remove(Animated);
        _stillStale = true;
    }

    /// <summary>Rewrites the animated targets <paramref name="camera"/>
    /// shows for frame time <paramref name="t"/>. Returns the frame time the
    /// next frame is wanted at: <paramref name="t"/> or earlier while a pulse
    /// runs, a later time while only faded-out rings are in view, null when
    /// nothing moves (<see cref="ReducedMotion"/>, or no animated target in
    /// view; a camera that brings one into view runs this again).</summary>
    public double? WriteAnimated(double t, AisScene scene, MapCamera camera)
    {
        if (_animatedCount == 0 || (_reducedMotion && !_stillStale)) return null;
        var opacities = scene.Opacities;
        var (beaconScale, beaconOpacity) = _reducedMotion ? (1.0, 1.0) : AisPulse.Beacon(t);
        var (ringScale, ringOpacity) = _reducedMotion ? (AisPulse.StillRingScale, 1.0) : AisPulse.Ring(t);
        var ringRect = _atlas.SpriteRect(_ring);
        bool beacons = false, rings = false;
        int n = 0;
        for (int i = 0; i < _animatedCount; i++)
        {
            var (slot, motion) = _animated[i];
            bool isBeacon = motion == Motion.Beacon;
            var full = isBeacon ? _atlas.SpriteRect(_shown[slot]) : ringRect;
            if (full.IsEmpty) continue;
            var drawn = _drawn[slot];
            if (!_reducedMotion)
            {
                // As far as it gets at its largest; the ring's sprite is that.
                double reach = Math.Max(full.WidthPx, full.HeightPx) / 2 * (isBeacon ? AisPulse.BeaconMaxScale : 1);
                if (!ViewBox.Shows(camera, drawn, reach)) continue;
                if (isBeacon) beacons = true;
                else rings = true;
            }
            var rect = Scaled(full, isBeacon ? beaconScale : ringScale / AisPulse.RingMaxScale);
            QuadRecord.WriteSprite(Grow(ref _animatedRecords, n), (float)(drawn.X - _origin.X), (float)(drawn.Y - _origin.Y),
                rect, 0, 0, 0, northUp: false, Rgba.White.WithOpacity((isBeacon ? beaconOpacity : ringOpacity) * opacities[slot]));
            n++;
        }
        _scene.SetOrRemove(Animated, _origin, _animatedRecords.AsSpan(0, n * QuadRecord.Floats), AnimatedOrder);
        _stillStale = false;
        if (beacons || (rings && ringOpacity > 0)) return t;
        return rings ? AisPulse.NextRing(t) : null;
    }

    /// <summary>
    /// Offers every target's marker and crosses near the query, where they
    /// were last drawn and only once drawn: each is rejected by a box of the
    /// tester's reach around it first. A beacon is its bullseye in the
    /// animated batch.
    /// </summary>
    public void Test(HitTester tester, AisScene scene)
    {
        var touch = tester.World;
        double scale = tester.Camera.Scale;
        double crossReach = tester.ReachPx(CrossPx / 2) * Math.Sqrt(2) / scale;
        var overlays = scene.CpaOverlays;
        var cpaPoints = scene.CpaPoints;
        var hasOwnCpa = scene.HasOwnCpaPoint;
        var ownCpaPoints = scene.OwnCpaPoints;
        int slots = Math.Min(scene.SlotCount, _generation.Length);
        for (int slot = 0; slot < slots; slot++)
        {
            // A target added since the last write has no marker on screen yet.
            if (!scene.IsLive(slot) || _generation[slot] != scene.Generation(slot)) continue;
            int generation = _generation[slot];
            float icon = _iconPx[slot];
            // Where the marker is drawn, if it is: the box's diagonal covers
            // the screen-aligned rect at any bearing.
            var drawn = _drawn[slot];
            if (_shown[slot] >= 0 && Near(drawn, touch, tester.ReachPx(icon / 2) * Math.Sqrt(2) / scale))
            {
                var target = _beacon[slot]
                    ? new HitTarget(SceneSlot.Icons, AnimatedOrder, Animated, AisHitKey.Of(slot, generation, AisHitPart.Marker))
                    : new HitTarget(SceneSlot.Icons, MarkerOrder, Markers, AisHitKey.Of(slot, generation, AisHitPart.Marker));
                tester.TestIcon(target, drawn, IconRect.Centered(icon, icon));
            }
            if (overlays[slot] == AisCpaOverlay.None) continue;
            var cross = new HitTarget(SceneSlot.Icons, CrossOrder, Crosses, AisHitKey.Of(slot, generation, AisHitPart.Cross));
            if (Near(cpaPoints[slot], touch, crossReach))
                tester.TestIcon(cross, cpaPoints[slot], IconRect.Centered(CrossPx, CrossPx));
            if (hasOwnCpa[slot] && Near(ownCpaPoints[slot], touch, crossReach))
                tester.TestIcon(cross, ownCpaPoints[slot], IconRect.Centered(CrossPx, CrossPx));
        }
    }

    /// <summary>Takes the batches out of the scene for good.</summary>
    public void Destroy()
    {
        _scene.Destroy(Crosses);
        _scene.Destroy(Markers);
        _scene.Destroy(Animated);
        _animatedCount = 0;
    }

    // The sprite a slot draws: the one it asks for once the atlas has it,
    // else the one it drew before (none for a target never drawn).
    private int Choose(int slot, int wanted)
    {
        if (!_atlas.SpriteRect(wanted).IsEmpty) return _sprite[slot] = wanted;
        int previous = _sprite[slot];
        return previous >= 0 && !_atlas.SpriteRect(previous).IsEmpty ? previous : -1;
    }

    private static void Add<T>(ref T[] items, ref int count, T item)
    {
        Buffers.EnsureCapacityKeeping(ref items, count + 1);
        items[count++] = item;
    }

    private void WriteCross(ref int crosses, WorldPoint point, in AtlasRect rect)
    {
        QuadRecord.WriteSprite(Grow(ref _crossRecords, crosses), (float)(point.X - _origin.X), (float)(point.Y - _origin.Y),
            rect, 0, 0, 0, northUp: false, Rgba.White);
        crosses++;
    }

    // The span of record `index`, growing the array to hold it.
    private static Span<float> Grow(ref float[] records, int index)
    {
        Buffers.EnsureCapacityKeeping(ref records, (index + 1) * QuadRecord.Floats);
        return records.AsSpan(index * QuadRecord.Floats, QuadRecord.Floats);
    }

    // A point of a target next to its marker's copy.
    private static WorldPoint Near(WorldPoint p, WorldPoint marker) => new(WorldWrap.Continue(p.X, marker.X), p.Y);

    // Whether `p` (in any copy) is within `reach` world units of the touch
    // on both axes.
    private static bool Near(WorldPoint p, WorldPoint touch, double reach) =>
        Math.Abs(Projection.UnwrapNear(p.X, touch.X) - touch.X) <= reach && Math.Abs(p.Y - touch.Y) <= reach;

    private static AtlasRect Scaled(in AtlasRect rect, double scale) =>
        rect with { WidthPx = (float)(rect.WidthPx * scale), HeightPx = (float)(rect.HeightPx * scale) };

    private void EnsureSlots(int slots)
    {
        if (_generation.Length >= slots) return;
        int capacity = Math.Max(slots, Math.Max(16, _generation.Length * 2));
        Array.Resize(ref _generation, capacity);
        Array.Resize(ref _drawn, capacity);
        Array.Resize(ref _sprite, capacity);
        Array.Resize(ref _shown, capacity);
        Array.Resize(ref _iconPx, capacity);
        Array.Resize(ref _beacon, capacity);
    }

    private static SpriteShape BeaconShape(BeaconKind kind) => kind switch
    {
        BeaconKind.Sart => SpriteShape.SartBeacon,
        BeaconKind.Mob => SpriteShape.MobBeacon,
        BeaconKind.Epirb => SpriteShape.EpirbBeacon,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not a beacon"),
    };

    internal static SpriteSpec Chevron(Rgba fill, ShipCategory category) =>
        new(SpriteShape.Chevron, AisSymbols.AisIconPx, 0, fill, Rgba.Transparent, SpriteVariant.Target, category);

    internal static SpriteSpec RadarTarget(Rgba fill) =>
        new(SpriteShape.RadarTarget, AisSymbols.RadarIconPx, 0, fill, Rgba.Transparent);

    internal static SpriteSpec BeaconSprite(SpriteShape shape) =>
        new(shape, AisSymbols.BeaconIconPx, 0, Rgba.Transparent, Rgba.Transparent);

    internal static SpriteSpec Cross(Rgba fill, float strokePx) =>
        new(SpriteShape.Cross, CrossPx, strokePx, fill, Rgba.Transparent);
}
