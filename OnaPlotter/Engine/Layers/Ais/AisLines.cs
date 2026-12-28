using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>
/// The AIS targets' lines in <see cref="SceneSlot.CpaOverlays"/>, under the
/// markers:
/// <list type="bullet">
/// <item><see cref="Vectors"/>: each COG vector, 1.5 px dashed 6 4 in the
/// vector tone's colour (<see cref="AisColors.Vector"/>), with its tip as a 5 px dot;</item>
/// <item><see cref="Overlays"/>: each CPA overlay's projection from the
/// target to its closest-approach point (0.8 px, dashed 2 7, at 0.7) and the
/// closest-approach segment between the two points (at 0.85; 3 px and red for
/// an alarm, 1.6 px and amber for a warning, so that the width tells them
/// apart without the colour). With an own CPA point the own boat's
/// projection to it is drawn too, styled as the target's, from the own fix
/// the own-ship layer feeds (<see cref="AisLayer.SetBoatPosition"/>);
/// without an own CPA point only the target side is drawn.</item>
/// </list>
/// Every line starts at the marker's world copy (<see cref="AisMarkers.Drawn"/>)
/// and continues from it, written relative to the layer's origin near the
/// camera (<see cref="CameraOrigin"/>). Each batch is one path, painted once
/// where its lines cross. Allocation free once the arrays have grown.
/// </summary>
internal sealed class AisLines
{
    public const int VectorOrder = 0;
    public const int OverlayOrder = 1;

    public const float VectorWidthPx = 1.5f;
    public const float VectorDashPx = 6;
    public const float VectorGapPx = 4;
    public const float TipWidthPx = 5;
    public const float ProjectionWidthPx = 0.8f;
    public const float ProjectionDashPx = 2;
    public const float ProjectionGapPx = 7;
    public const double ProjectionOpacity = 0.7;
    public const float AlarmSegmentWidthPx = 3;
    public const float WarnSegmentWidthPx = 1.6f;
    public const double SegmentOpacity = 0.85;

    private readonly SceneBuffers _scene;
    private float[] _vectorRecords = [];
    private float[] _overlayRecords = [];

    public AisLines(SceneBuffers scene)
    {
        _scene = scene;
        Vectors = scene.Create(SceneSlot.CpaOverlays, BatchKind.Lines);
        Overlays = scene.Create(SceneSlot.CpaOverlays, BatchKind.Lines);
    }

    public BatchHandle Vectors { get; }
    public BatchHandle Overlays { get; }

    /// <summary>Whether the last <see cref="Write"/> drew an own projection
    /// line, so a new own fix has something to move.</summary>
    public bool DrewOwnProjection { get; private set; }

    /// <summary>Writes every live target's vector and overlay from where
    /// <paramref name="drawn"/> put its marker, relative to
    /// <paramref name="origin"/>; the own projections start at
    /// <paramref name="boat"/> (any world copy), none without it.</summary>
    public void Write(AisScene scene, ReadOnlySpan<WorldPoint> drawn, AisColors colors, WorldPoint origin, WorldPoint? boat)
    {
        bool drewOwn = false;
        var hasVector = scene.HasVector;
        var vectorEnds = scene.VectorEnds;
        var vectorTones = scene.VectorTones;
        var overlays = scene.CpaOverlays;
        var cpaPoints = scene.CpaPoints;
        var hasOwnCpa = scene.HasOwnCpaPoint;
        var ownCpaPoints = scene.OwnCpaPoints;

        int vectors = 0, lines = 0;
        double shipScale = colors.VectorScale;
        for (int slot = 0; slot < scene.SlotCount; slot++)
        {
            if (!scene.IsLive(slot)) continue;
            var start = drawn[slot];
            if (hasVector[slot])
            {
                var end = Continue(vectorEnds[slot], start);
                var color = colors.Vector(vectorTones[slot], scene.Static(slot).ShipColor, shipScale);
                Line(ref _vectorRecords, ref vectors, origin, start, end, VectorWidthPx, VectorDashPx, VectorGapPx, color);
                // The tip: a segment of no length is a round dot of its width.
                Line(ref _vectorRecords, ref vectors, origin, end, end, TipWidthPx, 0, 0, color);
            }
            var overlay = overlays[slot];
            if (overlay == AisCpaOverlay.None) continue;
            var lineColor = overlay == AisCpaOverlay.Alarm ? colors.AlarmLine : colors.WarnLine;
            var cpa = Continue(cpaPoints[slot], start);
            Line(ref _overlayRecords, ref lines, origin, start, cpa, ProjectionWidthPx, ProjectionDashPx, ProjectionGapPx,
                lineColor.WithOpacity(ProjectionOpacity));
            if (!hasOwnCpa[slot]) continue;
            var own = Continue(ownCpaPoints[slot], start);
            if (boat is { } b)
            {
                Line(ref _overlayRecords, ref lines, origin, new WorldPoint(WorldWrap.Continue(b.X, own.X), b.Y), own,
                    ProjectionWidthPx, ProjectionDashPx, ProjectionGapPx, lineColor.WithOpacity(ProjectionOpacity));
                drewOwn = true;
            }
            Line(ref _overlayRecords, ref lines, origin, own, cpa, SegmentWidth(overlay), 0, 0, lineColor.WithOpacity(SegmentOpacity));
        }
        DrewOwnProjection = drewOwn;
        _scene.SetOrRemove(Vectors, origin, _vectorRecords.AsSpan(0, vectors * LineRecord.Floats), VectorOrder);
        _scene.SetOrRemove(Overlays, origin, _overlayRecords.AsSpan(0, lines * LineRecord.Floats), OverlayOrder);
    }

    /// <summary>Offers every closest-approach segment near the query, its
    /// box grown by the tester's reach first.</summary>
    public void Test(HitTester tester, AisScene scene, ReadOnlySpan<int> generations)
    {
        var touch = tester.World;
        double reach = tester.ReachPx(AlarmSegmentWidthPx / 2) / tester.Camera.Scale;
        var overlays = scene.CpaOverlays;
        var cpaPoints = scene.CpaPoints;
        var hasOwnCpa = scene.HasOwnCpaPoint;
        var ownCpaPoints = scene.OwnCpaPoints;
        Span<WorldPoint> segment = stackalloc WorldPoint[2];
        int slots = Math.Min(scene.SlotCount, generations.Length);
        for (int slot = 0; slot < slots; slot++)
        {
            if (!scene.IsLive(slot) || generations[slot] != scene.Generation(slot)) continue;
            if (overlays[slot] == AisCpaOverlay.None || !hasOwnCpa[slot]) continue;
            // The segment in the copy next to the touch, for the box test;
            // the tester places it in the copy the camera shows itself.
            var own = new WorldPoint(Projection.UnwrapNear(ownCpaPoints[slot].X, touch.X), ownCpaPoints[slot].Y);
            var cpa = Continue(cpaPoints[slot], own);
            if (touch.X < Math.Min(own.X, cpa.X) - reach || touch.X > Math.Max(own.X, cpa.X) + reach
                || touch.Y < Math.Min(own.Y, cpa.Y) - reach || touch.Y > Math.Max(own.Y, cpa.Y) + reach) continue;
            segment[0] = own;
            segment[1] = cpa;
            tester.TestPolyline(new HitTarget(SceneSlot.CpaOverlays, OverlayOrder, Overlays,
                AisHitKey.Of(slot, generations[slot], AisHitPart.Segment)), segment, SegmentWidth(overlays[slot]));
        }
    }

    /// <summary>Takes the batches out of the scene for good.</summary>
    public void Destroy()
    {
        _scene.Destroy(Vectors);
        _scene.Destroy(Overlays);
    }

    private static float SegmentWidth(AisCpaOverlay overlay) =>
        overlay == AisCpaOverlay.Alarm ? AlarmSegmentWidthPx : WarnSegmentWidthPx;

    private static WorldPoint Continue(WorldPoint p, WorldPoint from) => new(WorldWrap.Continue(p.X, from.X), p.Y);

    private static void Line(ref float[] records, ref int count, WorldPoint origin, WorldPoint a, WorldPoint b,
        float widthPx, float dashPx, float gapPx, Rgba color)
    {
        Buffers.EnsureCapacityKeeping(ref records, (count + 1) * LineRecord.Floats);
        LineRecord.Write(records.AsSpan(count * LineRecord.Floats), (float)(a.X - origin.X), (float)(a.Y - origin.Y),
            (float)(b.X - origin.X), (float)(b.Y - origin.Y), 0, widthPx, dashPx, gapPx, color);
        count++;
    }
}
