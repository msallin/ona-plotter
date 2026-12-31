using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Models;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.ScreenAssert;
using SegmentPayload = OnaPlotter.Utilities.HistorySegmentRender.SegmentPayload;

namespace OnaPlotter.Tests.Engine.Layers;

/// <summary>
/// <see cref="HistoryTrackLayer"/> through <see cref="FakeGlBridge"/>: which
/// segment and fix a hit names, what its tooltip says, and a stop's dot in a
/// full atlas. The page around it is <c>HistoryMapTests</c>.
/// </summary>
public class HistoryTrackLayerTests
{
    private const double Lat = 54.3, Lon = 10.1;

    private sealed class Rig : ChartRig
    {
        public override GlEngineHost Host { get; }
        public HistoryTrackLayer Track { get; } = new();

        public Rig(int atlasCapacity = int.MaxValue)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                NullLogger<Rig>.Instance, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0);
            Packing = CappedPacking.On(Host.Atlas, atlasCapacity);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 14, 0);
            Host.AddHitSource(Track);
            Bridge.Settle();
        }

        public CappedPacking Packing { get; }

        public void Render(params SegmentPayload[] segments)
        {
            Track.Render(Host.Scene, Host.Atlas, segments, static _ => new Rgba(200, 80, 20, 255), Camera, 0);
            Write();
        }

        /// <summary>Writes the track once the atlas has built what was asked
        /// for, as the page does.</summary>
        public void Write()
        {
            Host.RequestFrame();
            Bridge.Settle();
            Track.Write(Host.Scene);
            Host.RequestFrame();
            Bridge.Settle();
        }

        public SegmentPayload Segment(int index, SegmentStyle style, params (double X, double Y, double? Depth)[] fixes) =>
            new(index, fixes.Select(f =>
            {
                var (lat, lon) = Projection.ToLatLon(Camera.ScreenToWorld(new ScreenPoint(f.X, f.Y)));
                return new TrackPoint(default, lat, lon, null, null, null, null, null, null, f.Depth);
            }).ToArray(), style, "red", $"Trip {index}", Unit.Meters);

        /// <summary>The tooltip under a screen point, null over none.</summary>
        public string? TooltipAt(double x, double y)
        {
            var hit = Hit(x, y);
            if (!hit.IsHit) return null;
            var (segment, point) = Track.Resolve(hit, Host.Hits);
            return HistoryTrackLayer.TooltipAt(segment, point);
        }

        public HitResult Hit(double x, double y) => Host.HitTest(new ScreenPoint(x, y), PointerKind.Mouse);

        /// <summary>The batch of the segment at a screen point.</summary>
        public BatchHandle BatchAt(double x, double y) => Hit(x, y).Target.Batch;
    }

    [Test]
    public async Task The_Tooltip_Of_A_Trip_Has_The_Depth_Of_The_Fix_Nearest_The_Pointer()
    {
        var rig = new Rig();
        rig.Render(rig.Segment(3, SegmentStyle.Moving, (200, 300, null), (400, 300, 3.14), (600, 300, 8)),
            rig.Segment(4, SegmentStyle.Moving, (700, 100, 2), (700, 500, 5)));

        await Assert.That(rig.TooltipAt(700, 110)).IsEqualTo("Trip 4<br>Depth here: 2.0 m");
        await Assert.That(rig.TooltipAt(700, 490)).IsEqualTo("Trip 4<br>Depth here: 5.0 m");
        await Assert.That(rig.TooltipAt(210, 300)).IsEqualTo("Trip 3");
        await Assert.That(rig.TooltipAt(390, 300)).IsEqualTo("Trip 3<br>Depth here: 3.1 m");
        await Assert.That(rig.TooltipAt(410, 300)).IsEqualTo("Trip 3<br>Depth here: 3.1 m");
        await Assert.That(rig.TooltipAt(590, 300)).IsEqualTo("Trip 3<br>Depth here: 8.0 m");
        await Assert.That(rig.TooltipAt(400, 500)).IsNull();
    }

    [Test]
    public async Task A_Stop_Is_One_Place_And_Its_Tooltip_Has_No_Depth()
    {
        var rig = new Rig();
        rig.Render(rig.Segment(0, SegmentStyle.StationaryDot, (400, 300, 3.14)));

        await Assert.That(rig.TooltipAt(402, 301)).IsEqualTo("Trip 0");
    }

    // The drawn edge plus 1 px, as the mouse reaches.
    [Test]
    [Arguments(SegmentStyle.Moving, 2.75)]
    [Arguments(SegmentStyle.StationaryLine, 2.25)]
    [Arguments(SegmentStyle.StationaryDot, 6.5)]
    public async Task A_Segment_Is_Hit_Within_Its_Drawn_Width(SegmentStyle style, double reach)
    {
        var rig = new Rig();
        rig.Render(style == SegmentStyle.StationaryDot
            ? rig.Segment(0, style, (400, 300, null))
            : rig.Segment(0, style, (200, 300, null), (600, 300, null)));

        await Assert.That(rig.Hit(400, 300 + reach - 0.25).IsHit).IsTrue();
        await Assert.That(rig.Hit(400, 300 + reach + 0.25).IsHit).IsFalse();
    }

    // Panned most of the way round the world, the view has the place again in
    // a copy the track is not drawn in.
    [Test]
    [Arguments(170, -145)]
    [Arguments(-145, 170)]
    public async Task A_Segment_Is_Hit_Only_In_The_World_Copy_It_Is_Drawn_In(double lon, double pannedTo)
    {
        var rig = new Rig();
        rig.Camera.JumpTo(Projection.ToWorld(Lat, lon), 3, 0);
        rig.Render(rig.Segment(0, SegmentStyle.StationaryDot, (400, 300, null)));
        await Assert.That(rig.Hit(400, 300).IsHit).IsTrue();
        var drawn = rig.Camera.ScreenToWorld(new ScreenPoint(400, 300));

        rig.Camera.JumpTo(Projection.ToWorld(Lat, pannedTo), 3, 0);

        var other = rig.Camera.WorldToScreen(new WorldPoint(drawn.X - Math.Sign(lon), drawn.Y));
        await Assert.That(other.X).IsBetween(0, rig.Camera.ViewportWidth);
        await Assert.That(rig.Hit(other.X, other.Y).IsHit).IsFalse();
    }

    // Above the top edge, by less than half the width and the smoothed edge
    // of one px, and by more.
    [Test]
    [Arguments(SegmentStyle.Moving, 2.0, true)]
    [Arguments(SegmentStyle.Moving, 3.5, false)]
    [Arguments(SegmentStyle.StationaryDot, 6.0, true)]
    [Arguments(SegmentStyle.StationaryDot, 7.0, false)]
    public async Task A_Segment_Is_Drawn_While_Its_Width_Reaches_Into_The_View(SegmentStyle style, double above, bool drawn)
    {
        var rig = new Rig();
        rig.Render(style == SegmentStyle.StationaryDot
            ? rig.Segment(0, style, (400, -above, null))
            : rig.Segment(0, style, (200, -above, null), (600, -above, null)));
        var batch = rig.BatchAt(400, -above);

        rig.Track.Cull(rig.Host.Scene, rig.Camera);
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.DrawOrder.Contains(batch.Value)).IsEqualTo(drawn);
    }

    [Test]
    public async Task A_Stop_The_Atlas_Has_No_Room_For_Comes_Once_It_Has()
    {
        var rig = new Rig(atlasCapacity: 0);
        rig.Render(rig.Segment(0, SegmentStyle.StationaryDot, (400, 300, null)));
        var batch = rig.BatchAt(400, 300);
        await Assert.That(rig.Has(batch)).IsFalse();

        rig.Packing.Capacity = 10;
        rig.Host.Atlas.Invalidate();
        rig.Write();

        await IsAt(rig.QuadAt(batch), 400, 300);
    }
}
