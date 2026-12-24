using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.OwnShip;

/// <summary>
/// The own boat's sprite in <see cref="SceneSlot.Icons"/>,
/// <see cref="BoatSizePx"/> square.
/// With a true direction it is the own chevron (<c>makeBoatSvg</c>,
/// <see cref="SpriteVariant.Own"/>) turned with the chart by that angle;
/// without one it is the ring with no bow (<c>makeOwnNoHeadingSvg</c>,
/// <see cref="SpriteShape.OwnRing"/>), never turned. A stale fix draws it at
/// <see cref="StaleOpacity"/> (<c>markBoatStale</c>). A new colour's sprite
/// not built yet draws the boat in the sprite it had. Above the AIS
/// targets, the waypoints and the destination markers
/// (<see cref="DestinationMarker"/>), under a MOB
/// (Leaflet's <c>zIndexOffset</c> 1000 against the MOB's 2000).
/// Allocation free.
/// </summary>
internal sealed class OwnShipMarkers : IDisposable
{
    /// <summary>The own boat's box, CSS px (<c>makeIcon(..., 30)</c>).</summary>
    public const float BoatSizePx = 30;

    /// <summary>The boat's opacity while its fix is stale
    /// (<c>STALE_BOAT_OPACITY</c>).</summary>
    public const double StaleOpacity = 0.35;

    /// <summary>Draw order of the boat in <see cref="SceneSlot.Icons"/>:
    /// above the AIS targets (0 .. 2) and the waypoints (100), under the
    /// MOBs (<see cref="WaypointLayer.MobOrder"/>).</summary>
    public const int BoatOrder = 900;

    /// <summary>Draw order of the course line's destination marker (Leaflet's
    /// <c>zIndexOffset: 800</c>), under the boat.</summary>
    public const int DestinationOrder = 800;

    private readonly SceneBuffers _scene;
    private readonly float[] _boatRecord = new float[QuadRecord.Floats];
    private readonly AtlasSprite _chevron;
    private readonly AtlasSprite _ring;
    private bool _disposed;

    public OwnShipMarkers(SceneBuffers scene, SpriteAtlas atlas)
    {
        _scene = scene;
        _chevron = new AtlasSprite(atlas);
        _ring = new AtlasSprite(atlas);
        Boat = scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
    }

    public BatchHandle Boat { get; }

    /// <summary>Asks the atlas for the sprites in this colour; a new
    /// one adds sprites, built in the next frame.</summary>
    public void AddSprites(Rgba own)
    {
        _chevron.Ask(new SpriteSpec(SpriteShape.Chevron, BoatSizePx, 0, own, own, SpriteVariant.Own));
        _ring.Ask(new SpriteSpec(SpriteShape.OwnRing, BoatSizePx, 0, own, Rgba.White));
    }

    /// <summary>The boat at <paramref name="drawn"/> (its world copy on
    /// screen), relative to <paramref name="origin"/>: the chevron turned to
    /// <paramref name="iconTrueRad"/> from true north, or the ring without
    /// one; faded while <paramref name="stale"/>. Null takes it off.</summary>
    public void WriteBoat(WorldPoint? drawn, double? iconTrueRad, bool stale, WorldPoint origin)
    {
        bool heading = iconTrueRad is double r && double.IsFinite(r);
        var rect = (heading ? _chevron : _ring).Rect;
        if (drawn is not { } at || rect.IsEmpty)
        {
            _scene.Remove(Boat);
            return;
        }
        QuadRecord.WriteSprite(_boatRecord, (float)(at.X - origin.X), (float)(at.Y - origin.Y), rect, 0, 0,
            heading ? (float)iconTrueRad!.Value : 0, northUp: heading, Rgba.White.WithOpacity(stale ? StaleOpacity : 1));
        _scene.Set(Boat, origin, _boatRecord, BoatOrder);
    }

    /// <summary>Destroys the batch. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scene.Destroy(Boat);
    }
}
