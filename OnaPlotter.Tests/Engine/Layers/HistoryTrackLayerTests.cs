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
        public string? TooltipAt(double x, double y) =>
            Track.TryResolve(Hit(x, y), Host.Hits, out var segment, out int point) ? HistoryTrackLayer.TooltipAt(segment, point) : null;

        public HitResult Hit(double x, double y) => Host.HitTest(new ScreenPoint(x, y), PointerKind.Mouse);

        /// <summary>The batch of the segment at a screen point.</summary>
        public BatchHandle BatchAt(double x, double y) => Hit(x, y).Target.Batch;
    }

    [Test]
    public async Task The_Tooltip_Of_A_Trip_Has_The_Depth_Of_The_Fix_Nearest_The_Pointer()
    {
        var rig = new Rig();
        rig.Render(rig.Segment(3, SegmentStyle.Moving, (200, 300, null), (400, 300, 3.14), (600, 300, 8)));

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

    [Test]
    public async Task A_Hit_Of_Another_Layer_Or_Of_The_Track_Before_Names_No_Segment()
    {
        var rig = new Rig();
        rig.Render(rig.Segment(0, SegmentStyle.Moving, (200, 300, null), (400, 300, null)),
            rig.Segment(1, SegmentStyle.Moving, (400, 500, null), (600, 500, null)));
        HitResult first = rig.Hit(300, 300), second = rig.Hit(500, 500);
        await Assert.That(first.IsHit && second.IsHit).IsTrue();

        rig.Render(rig.Segment(0, SegmentStyle.Moving, (200, 300, null), (400, 300, null)));

        await Assert.That(Resolves(first)).IsFalse();
        await Assert.That(Resolves(second)).IsFalse();
        await Assert.That(Resolves(first with { Target = first.Target with { Key = -1 } })).IsFalse();
        await Assert.That(Resolves(rig.Hit(300, 300))).IsTrue();

        bool Resolves(HitResult hit) => rig.Track.TryResolve(hit, rig.Host.Hits, out _, out _);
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
