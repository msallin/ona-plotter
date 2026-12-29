using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Radar;

/// <summary>
/// One radar's overlay on the chart: its spoke stream
/// (<see cref="RadarStreamStateMachine"/> over the layer's transport), its
/// picture (<see cref="RadarPolarImage"/>, painted by
/// <see cref="RadarFrameProcessor"/>), centred on its antenna, and
/// what it puts on the chart: its textures
/// (<see cref="RadarPictureTextures"/>), the picture batch
/// (<see cref="RadarRecord"/>) and the range rings
/// (<see cref="RadarRings"/>).
/// <list type="bullet">
/// <item><b>Frames</b> (<see cref="HandleFrame"/>, on the socket's
/// callbacks) only paint the C# picture and ask for a frame; the GPU sees
/// the rows they changed in the next frame's Layers stage
/// (<see cref="Draw"/>), each run of dirty rows one upload straight from the
/// picture's memory.</item>
/// <item><b>Out of view</b> nothing painted is sent and the chart is not
/// drawn again for it; the first frame that shows the picture sends all of
/// it.</item>
/// <item><b>The antenna</b> is the own boat's fix plus the radar's
/// <see cref="RadarAntennaOffset"/>, turned by the own true heading, else by
/// the one the spokes' bearings carry, else by the last one known; on the fix
/// until there was any. An offset learnt late or corrected takes the painted
/// echoes along: they were misplaced, the boat did not move.</item>
/// <item><b>True motion.</b> A spoke is painted about the antenna's place it
/// came in at and stays there over the ground while the boat moves on
/// (<see cref="RadarSpokeOrigins"/>); the rings go with the antenna.</item>
/// <item><b>No fix.</b> A frame that painted while there is no live own fix
/// answers <see cref="RadarFrameOutcome.Unanchored"/> (NoFix): the picture keeps
/// painting off the chart and comes back placed with the next fix. What was
/// painted under the fix stays where it was put until a frame comes without
/// one, or the stream loses the picture: on a page shown again every reading
/// is stale until fresh data arrives, and its kept picture still belongs
/// where the boat was.</item>
/// <item><b>No GPU room.</b> While the GPU does not hold the textures, nothing
/// of the picture is on the chart (no picture, no rings, no labels). While it
/// has no room for them (<see cref="RadarPictureTextures.Undrawable"/>) its
/// frames answer <see cref="RadarFrameOutcome.Undrawable"/> (NoGpu, the NO
/// OVERLAY chip), never live over an empty chart.</item>
/// <item><b>Bearing trim</b> turns the drawn picture by whole spokes in the
/// shader, so a new trim turns all of it at once; the picture is painted
/// untrimmed.</item>
/// <item><b>Clutter filter</b> is the colour table: a flip re-uploads 1 KB
/// and applies to the whole picture.</item>
/// <item><b>Context loss</b> takes the textures; the picture stays in C#
/// and is on the chart again with the restore's first frame.</item>
/// </list>
/// A frame in which nothing it draws changed writes nothing. Nothing here
/// allocates per spoke frame or per drawn frame.
/// </summary>
internal sealed class RadarPicture : IRadarFrameHandler, IDisposable
{
    /// <summary>Draw order of the rings in <see cref="SceneSlot.Routes"/>:
    /// under the own ship's lines (100 and up).</summary>
    public const int RingsOrder = 50;

    private readonly RadarLayer _layer;
    private readonly GlEngineHost _host;
    private readonly RadarFrameProcessor _processor;
    private readonly RadarStreamStateMachine _stream;
    private readonly RadarPictureTextures _textures;
    private readonly RadarRings _rings = new();
    private readonly float[] _record = new float[RadarRecord.Floats];
    private readonly string[] _ringTexts = new string[RadarRings.MaxCount];
    private bool _placed;
    private RadarAntennaOffset _antennaOffset;
    private double? _antennaHeading;
    // The heading the antenna's place in use stands for.
    private double? _placedHeading;
    // The last live fix, once there was one.
    private (double Lat, double Lon)? _fix;
    // Where the antenna was at the last fix, and whether the picture holds
    // echoes painted under a fix: they stay there while the fix is away.
    private double _latitude;
    private double _longitude;
    private bool _holdsPlace;
    private bool _disposed;
    // What the batches were last written from; equal values write nothing.
    private WorldPoint _at;
    private WorldPoint _centre;
    // The picture's square, from its centre.
    private WorldPoint _northWest;
    private WorldPoint _southEast;
    private long _cameraVersion = -1;
    private uint _writtenRange;
    private int _writtenExtent;
    private int _writtenTrim;
    // The ring texts: built for this count, range and unit.
    private int _textsCount;
    private uint _textsRange;
    private Unit _textsUnit = Unit.NauticalMiles;

    public RadarPicture(RadarLayer layer, GlEngineHost host, RadarOverlayStartConfig cfg, long labelKeyBase, Uri url,
        RadarPolarImage image, bool paused, IRadarSpokeTransport transport, TimeProvider time, ILogger logger)
    {
        _layer = layer;
        _host = host;
        RadarId = cfg.RadarId;
        _antennaOffset = cfg.AntennaOffset;
        _antennaHeading = layer.HeadingRad;
        LabelKeyBase = labelKeyBase;
        float opacity = (float)cfg.Opacity;
        Opacity = float.IsFinite(opacity) ? Math.Clamp(opacity, 0, 1) : 0.75f;
        _processor = new RadarFrameProcessor(RadarId, image, cfg.Range, logger)
        {
            UseWireBearing = cfg.UseWireBearing,
            HeadingRad = layer.HeadingRad,
            WireHeadingRead = OnWireHeading,
        };
        _textures = new RadarPictureTextures(host, RadarId, image, TakeOff, logger);
        Picture = host.Scene.Create(SceneSlot.RadarSweep, BatchKind.RadarPolar);
        Rings = host.Scene.Create(SceneSlot.Routes, BatchKind.Lines);
        _stream = new RadarStreamStateMachine(RadarId, url, image.Spokes, paused, transport, this, time, logger);
        _stream.StateChanged += layer.RaiseState;
        _stream.PictureLost += ClearPicture;
        _stream.PictureKept += OnPictureKept;
        _stream.OldEchoesLost += OnOldEchoesLost;
    }

    public string RadarId { get; }

    /// <summary>The first of this picture's ring label keys, one per ring,
    /// never another picture's.</summary>
    public long LabelKeyBase { get; }

    public float Opacity { get; }

    public RadarPolarImage Image => _processor.Image;

    public RadarFrameProcessor Processor => _processor;

    public RadarStreamStateMachine Stream => _stream;

    /// <summary>The picture's batch.</summary>
    public BatchHandle Picture { get; }

    /// <summary>The range rings' batch.</summary>
    public BatchHandle Rings { get; }

    /// <summary>Moves whenever the rings or where they sit changed: the
    /// layer offers their labels again.</summary>
    public int LabelVersion { get; private set; }

    /// <summary>The rings drawn now (0 for none), for the labels.</summary>
    public int RingCount => _placed ? _rings.RingCount : 0;

    /// <summary>Ring <paramref name="ring"/>'s top, where its label sits.</summary>
    public WorldPoint RingTop(int ring) => new(_centre.X, _centre.Y + _rings.TopOffset(ring));

    /// <summary>Ring <paramref name="ring"/>'s label ("0.5 nm"), built once
    /// per count, range and unit.</summary>
    public string RingText(int ring)
    {
        var unit = _layer.DistanceUnit;
        uint range = _processor.Range;
        int count = _rings.RingCount;
        if (_textsCount != count || _textsRange != range || _textsUnit != unit)
        {
            for (int i = 0; i < count; i++)
                _ringTexts[i] = DistanceRings.LabelText(RadarRings.RadiusMetres(i, count, range), unit);
            _textsCount = count;
            _textsRange = range;
            _textsUnit = unit;
        }
        return _ringTexts[ring];
    }

    /// <summary>What the GPU holds of it, for tests.</summary>
    internal RadarPictureTextures Textures => _textures;

    public void Connect() => _stream.Connect();

    /// <summary>Own true heading in radians, null when unknown; read per frame.</summary>
    public void SetHeading(double? headingRad)
    {
        _processor.HeadingRad = headingRad;
        if (headingRad is double heading) TurnAntenna(heading);
    }

    /// <summary>Where the antenna sits from the GPS.</summary>
    public void SetAntennaOffset(RadarAntennaOffset offset)
    {
        if (offset == _antennaOffset) return;
        _antennaOffset = offset;
        CorrectAntenna();
    }

    // The spokes about to be painted are sent from where it turns the antenna.
    private void OnWireHeading(double heading)
    {
        TurnAntenna(heading);
        FollowFix();
    }

    // The antenna swings about the GPS.
    private void TurnAntenna(double heading)
    {
        bool first = _antennaHeading is null;
        _antennaHeading = heading;
        if (_antennaOffset == default) return;
        if (first) CorrectAntenna();
        else _host.RequestFrame();
    }

    // The antenna was elsewhere than taken for all along, so the echoes
    // painted about it, kept relative to it, go with it. A move or swing not
    // followed yet is no part of that: it is motion, for FollowFix.
    private void CorrectAntenna()
    {
        if (_fix is not var (lat, lon)) return;
        _placedHeading ??= _antennaHeading;
        (_latitude, _longitude) = AntennaAt(lat, lon, _placedHeading);
        _host.RequestFrame();
    }

    public void SetUseWireBearing(bool value) => _processor.UseWireBearing = value;

    /// <summary>One spoke frame: painted into the picture, a frame asked
    /// for. Painted with no live own fix is
    /// <see cref="RadarFrameOutcome.Unanchored"/> (NoFix), painted while the
    /// picture cannot be drawn <see cref="RadarFrameOutcome.Undrawable"/>
    /// (NoGpu).</summary>
    public RadarFrameOutcome HandleFrame(ReadOnlySpan<byte> frame, ref RadarSocketStats stats)
    {
        bool noFix = !FollowFix();
        // The echoes placed at the old fix do not mix with the ones to come.
        if (noFix && _holdsPlace) ClearPicture();
        var outcome = _processor.HandleFrame(frame, ref stats);
        if (outcome == RadarFrameOutcome.Painted)
        {
            // No fix first: an unplaced picture is not drawn whatever the
            // GPU, so NO FIX says what the helm can fix.
            _holdsPlace = !noFix;
            if (noFix) outcome = RadarFrameOutcome.Unanchored;
            else if (_textures.Undrawable) outcome = RadarFrameOutcome.Undrawable;
        }
        if (outcome is not (RadarFrameOutcome.BadFrame or RadarFrameOutcome.Refused))
            _host.RequestFrame();
        return outcome;
    }

    /// <summary>The control range C# knows (metres), until a spoke carries one.</summary>
    public void SetControlRange(int range)
    {
        _processor.SetControlRange(range);
        _host.RequestFrame();
    }

    public void SetPaused(bool paused)
    {
        if (paused) _stream.Pause();
        else _stream.Resume();
    }

    private void ClearPicture()
    {
        Image.Reset();
        _holdsPlace = false;
        _host.RequestFrame();
    }

    private void OnPictureKept()
    {
        Image.KeepAsOld();
        _host.RequestFrame();
    }

    private void OnOldEchoesLost()
    {
        Image.ClearOld();
        _host.RequestFrame();
    }

    /// <summary>
    /// The Layers stage: places the picture on its antenna (or takes it off
    /// the chart), writes its record and its rings when what they show
    /// changed and, while it is in view, uploads what was painted since the
    /// last upload.
    /// </summary>
    public void Draw(MapCamera camera)
    {
        if (_disposed) return;
        if ((!FollowFix() && !_holdsPlace) || !_textures.EnsureMade())
        {
            TakeOff();
            return;
        }

        double lat = _latitude, lon = _longitude;
        var at = Projection.ToWorld(lat, lon);
        bool moved = !_placed || at != _at;
        if (moved || camera.Version != _cameraVersion)
        {
            _cameraVersion = camera.Version;
            var centre = WorldWrap.NearView(at, camera);
            moved |= centre != _centre;
            _centre = centre;
        }
        _at = at;
        _placed = true;
        uint range = _processor.Range;
        int trim = RadarSpokeMath.BearingTrimSpokes(_layer.BearingCorrectionDeg, Image.Spokes);
        int extent = Image.CellsPerSpoke + Image.Origins.MaxOffsetCells;
        if (moved || range != _writtenRange || trim != _writtenTrim || extent != _writtenExtent)
        {
            WriteRecord(lat, lon, at, range, extent, trim);
            _writtenRange = range;
            _writtenExtent = extent;
            _writtenTrim = trim;
        }
        WriteRings(lat, lon, camera.Scale, moved);
        // The textures are made out of view too, so that NoGpu is true there. Last:
        // should an upload throw, what is placed is written all the same.
        if (new ViewBox(camera).Touches(_centre + _northWest, _centre + _southEast, 0)) _textures.Send();
    }

    // Moves the antenna with the live own fix, if there is one: what is
    // painted stays over the ground behind it. False without one.
    private bool FollowFix()
    {
        if (_layer.BoatLatitude is not double lat || _layer.BoatLongitude is not double lon) return false;
        bool sameFix = _fix == (lat, lon);
        if (sameFix && _antennaOffset == default)
        {
            _placedHeading = _antennaHeading;
            return true;
        }
        bool first = _fix is null;
        _fix = (lat, lon);
        (lat, lon) = AntennaAt(lat, lon, _antennaHeading);
        if (!first && (lat != _latitude || lon != _longitude))
        {
            var from = Projection.ToWorld(_latitude, _longitude);
            var to = Projection.ToWorld(lat, lon);
            double x = WorldWrap.Continue(to.X, from.X) - from.X, y = to.Y - from.Y;
            var (nw, se) = SquareAbout(lat, lon, _processor.Range);
            double diameter = 2 * Image.CellsPerSpoke;
            // A compass is never still: a swing nobody can see re-places
            // nothing. It is measured from the place in use, so small ones
            // add up; under half a cell, so the echoes painted meanwhile are
            // in their place after a zoom in too.
            double unseen = Math.Min(RadarRings.TolerancePx / _host.Camera.Scale, (se.X - nw.X) / diameter / 2);
            if (sameFix && Math.Max(Math.Abs(x), Math.Abs(y)) <= unseen)
            {
                _placedHeading = _antennaHeading;
                return true;
            }
            if (_holdsPlace)
            {
                Image.MoveAntenna(Cells(x, se.X - nw.X, diameter), Cells(y, se.Y - nw.Y, diameter));
            }
        }
        _latitude = lat;
        _longitude = lon;
        _placedHeading = _antennaHeading;
        return true;

        // At a pole the projected square has no height.
        static double Cells(double travel, double side, double diameter) => side > 0 ? travel / side * diameter : 0;
    }

    // The antenna's place for a fix. Example: 10 m forward, heading east
    // (pi/2) -> 10 m east of the fix; 10 m to starboard -> 10 m south of it.
    private (double Lat, double Lon) AntennaAt(double lat, double lon, double? headingRad)
    {
        if (_antennaOffset == default || headingRad is not double heading) return (lat, lon);
        var (sin, cos) = Math.SinCos(heading);
        double north = _antennaOffset.Forward * cos - _antennaOffset.Starboard * sin;
        double east = _antennaOffset.Forward * sin + _antennaOffset.Starboard * cos;
        return (lat + north / GeoMath.MetersPerDegree, lon + east / MetresPerLongitudeDegree(lat));
    }

    // At the latitude clamped to the Mercator limit: none is 0 m.
    private static double MetresPerLongitudeDegree(double lat) => GeoMath.MetersPerDegree
        * Math.Cos(Math.Clamp(lat, -Projection.MaxLatitude, Projection.MaxLatitude) * GeoMath.DegToRad);

    // A flat-earth square of side twice the range, projected.
    private static (WorldPoint NorthWest, WorldPoint SouthEast) SquareAbout(double lat, double lon, uint range)
    {
        double dLat = range / GeoMath.MetersPerDegree;
        double dLon = range / MetresPerLongitudeDegree(lat);
        return (Projection.ToWorld(lat + dLat, lon - dLon), Projection.ToWorld(lat - dLat, lon + dLon));
    }

    // The square, relative to the antenna and widened about its middle to
    // `extent` cells either way, so the spokes sent from behind fit. The middle
    // is that of the projected square, poleward of the antenna.
    private void WriteRecord(double lat, double lon, WorldPoint at, uint range, int extent, int trim)
    {
        var (nw, se) = SquareAbout(lat, lon, range);
        double wider = (extent / (double)Image.CellsPerSpoke - 1) / 2;
        double padX = (se.X - nw.X) * wider, padY = (se.Y - nw.Y) * wider;
        _northWest = new WorldPoint(nw.X - padX, nw.Y - padY) - at;
        _southEast = new WorldPoint(se.X + padX, se.Y + padY) - at;
        double side = _southEast.Y - _northWest.Y;
        // At a pole the projected square has no height.
        double centreY = side > 0 ? -(_northWest.Y + _southEast.Y) / side * extent : 0;
        RadarRecord.Write(_record, (float)_northWest.X, (float)_northWest.Y, (float)_southEast.X, (float)_southEast.Y,
            _textures.Lut!.Id, _textures.Origins!.Id, _textures.PartIds, Image.Spokes, Image.CellsPerSpoke,
            extent, (float)centreY, _textures.RowsPerPart, trim, Opacity);
        _host.Scene.Set(Picture, _centre, _record);
    }

    private void WriteRings(double lat, double lon, double scale, bool moved)
    {
        int count = _layer.RingsEnabled ? _layer.RingsCount : 0;
        if (count == 0)
        {
            if (_rings.RingCount == 0) return;
            _rings.Clear();
            _host.Scene.Remove(Rings);
            LabelVersion++;
            return;
        }
        if (_rings.Update(count, _processor.Range, lat, lon, _layer.RingColor, scale, moved) || moved)
        {
            _host.Scene.Set(Rings, _centre, _rings.Records, RingsOrder);
            LabelVersion++;
        }
    }

    // Nothing of the picture on the chart.
    private void TakeOff()
    {
        if (!_placed && _rings.RingCount == 0) return;
        _placed = false;
        _rings.Clear();
        _host.Scene.Remove(Picture);
        _host.Scene.Remove(Rings);
        LabelVersion++;
    }

    /// <summary>Closes the stream and frees the textures and batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.StateChanged -= _layer.RaiseState;
        _stream.PictureLost -= ClearPicture;
        _stream.PictureKept -= OnPictureKept;
        _stream.OldEchoesLost -= OnOldEchoesLost;
        _stream.Dispose();
        _textures.Dispose();
        _host.Scene.Destroy(Picture);
        _host.Scene.Destroy(Rings);
    }
}
