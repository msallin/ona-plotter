using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Engine.Layers.Marks;

/// <summary>
/// <see cref="AtonLayer"/> through <see cref="FakeGlBridge"/>: the aids to
/// navigation of <c>atonLayer.js</c> on the GL chart. Every catalog kind has
/// its symbol, a snapshot is diffed by id (an equal one, a reset's re-push,
/// costs nothing), hiding keeps the set, a danger mark's name ranks first
/// but never pushes an alarm label aside, and a tap names the AtoN.
/// </summary>
public class AtonLayerTests
{
    private static AtonPayload Aton(MarkRig rig, string context, double x, double y, string symbol = "Cardinal",
        string side = "North", bool isVirtual = false, string? name = null)
    {
        var (lat, lon) = rig.At(x, y);
        return new AtonPayload(context, lat, lon, symbol, side, isVirtual, name ?? context, null, null, name);
    }

    private static async Task IsAt(ScreenPoint p, double x, double y, double within = 1e-3)
    {
        await Assert.That(p.X).IsEqualTo(x).Within(within);
        await Assert.That(p.Y).IsEqualTo(y).Within(within);
    }

    // --- Symbols -------------------------------------------------------------------------------

    [Test]
    public async Task Every_Catalog_Kind_Has_Its_Own_Symbol_In_The_Atlas_Real_And_Virtual()
    {
        var rig = new MarkRig();
        // Every type id the catalog knows, and one it does not.
        int?[] codes = [-1, 9, 10, 11, 12, 13, 14, 20, 21, 22, 23, 24, 25, 28, 29, 30, 99, null];
        var shapes = new Dictionary<(AtonSymbol, AtonSide), SpriteShape>();
        foreach (var code in codes)
        {
            var info = Lookup(code);
            shapes[(info.Symbol, info.Side)] = AtonLayer.ShapeOf(info.Symbol.ToString(), info.Side.ToString());
        }

        // One symbol per (kind, side), the unknown diamond only for Unknown.
        await Assert.That(shapes.Values.Distinct().Count()).IsEqualTo(shapes.Count);
        await Assert.That(shapes[(AtonSymbol.Cardinal, AtonSide.North)]).IsEqualTo(SpriteShape.AtonNorth);
        await Assert.That(shapes[(AtonSymbol.Cardinal, AtonSide.East)]).IsEqualTo(SpriteShape.AtonEast);
        await Assert.That(shapes[(AtonSymbol.Cardinal, AtonSide.South)]).IsEqualTo(SpriteShape.AtonSouth);
        await Assert.That(shapes[(AtonSymbol.Cardinal, AtonSide.West)]).IsEqualTo(SpriteShape.AtonWest);
        await Assert.That(shapes[(AtonSymbol.Lateral, AtonSide.Port)]).IsEqualTo(SpriteShape.AtonPort);
        await Assert.That(shapes[(AtonSymbol.Lateral, AtonSide.Starboard)]).IsEqualTo(SpriteShape.AtonStarboard);
        await Assert.That(shapes[(AtonSymbol.IsolatedDanger, AtonSide.None)]).IsEqualTo(SpriteShape.AtonIsolatedDanger);
        await Assert.That(shapes[(AtonSymbol.SafeWater, AtonSide.None)]).IsEqualTo(SpriteShape.AtonSafeWater);
        await Assert.That(shapes[(AtonSymbol.Special, AtonSide.None)]).IsEqualTo(SpriteShape.AtonSpecial);
        await Assert.That(shapes[(AtonSymbol.BaseStation, AtonSide.None)]).IsEqualTo(SpriteShape.AtonBaseStation);
        await Assert.That(shapes[(AtonSymbol.Unknown, AtonSide.None)]).IsEqualTo(SpriteShape.AtonUnknown);
        // Odd payloads fall back as buildAtonSvg does.
        await Assert.That(AtonLayer.ShapeOf("Cardinal", "None")).IsEqualTo(SpriteShape.AtonUnknown);
        await Assert.That(AtonLayer.ShapeOf("Lateral", "None")).IsEqualTo(SpriteShape.AtonStarboard);
        await Assert.That(AtonLayer.ShapeOf(null, null)).IsEqualTo(SpriteShape.AtonUnknown);

        // Each is in the atlas before any AtoN arrives, real and virtual (the
        // base station is never dashed), 28 px.
        var built = new HashSet<(SpriteShape, double, SpriteVariant)>();
        for (int i = 0; i < rig.Bridge.AtlasSprites.Length; i += SpriteSpec.Stride)
            built.Add(((SpriteShape)rig.Bridge.AtlasSprites[i], rig.Bridge.AtlasSprites[i + 1], (SpriteVariant)rig.Bridge.AtlasSprites[i + 5]));
        foreach (var shape in shapes.Values)
        {
            await Assert.That(built).Contains((shape, (double)AtonLayer.SizePx, SpriteVariant.Target));
            if (shape == SpriteShape.AtonBaseStation)
                await Assert.That(built).DoesNotContain((shape, (double)AtonLayer.SizePx, SpriteVariant.Virtual));
            else await Assert.That(built).Contains((shape, (double)AtonLayer.SizePx, SpriteVariant.Virtual));
        }
    }

    [Test]
    public async Task An_Aton_Is_Its_Symbol_Where_The_Server_Puts_It_Dashed_When_Virtual()
    {
        var rig = new MarkRig();
        await rig.Atons.SetAtonsAsync([
            Aton(rig, "atons.n", 300, 200),
            Aton(rig, "atons.v", 600, 400, "IsolatedDanger", "None", isVirtual: true),
        ]);

        // Drawn in the frame the snapshot arrives.
        rig.Bridge.Frame();

        var batch = rig.Atons.Set.Batch;
        var at = rig.On(batch);
        await IsAt(at[0], 300, 200);
        await IsAt(at[1], 600, 400);
        await Assert.That(rig.Sprites(batch)).IsEquivalentTo(
            [(SpriteShape.AtonNorth, 28.0, SpriteVariant.Target), (SpriteShape.AtonIsolatedDanger, 28.0, SpriteVariant.Virtual)],
            CollectionOrdering.Matching);
        var b = rig.Bridge.Batches[batch.Value];
        await Assert.That(b.Slot).IsEqualTo(SceneSlot.Icons);
        // Upright on screen: the letters are meant to be read.
        await Assert.That(b.Records[QuadRecord.NorthUp]).IsEqualTo(0f);
    }

    [Test]
    [Arguments(double.NaN, 10.0)]
    [Arguments(54.0, double.PositiveInfinity)]
    public async Task An_Aton_Without_A_Finite_Position_Is_Not_Drawn(double lat, double lon)
    {
        var rig = new MarkRig();

        await rig.Atons.SetAtonsAsync([new AtonPayload("atons.x", lat, lon, "Special", "None", false, "X", null, null)]);

        await Assert.That(rig.Atons.Set.Count).IsEqualTo(0);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task An_Aton_Is_Drawn_In_The_World_Copy_On_Screen_As_The_Camera_Goes_Round()
    {
        var rig = new MarkRig();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(MarkRig.Lat, 179.999), 16, 0), 0);
        await rig.Atons.SetAtonsAsync([new AtonPayload("atons.d", MarkRig.Lat, -179.999, "SafeWater", "None", false, "D", null, null)]);
        rig.Bridge.Frame();
        var at = rig.On(rig.Atons.Set.Batch).Single();
        await Assert.That(at.X).IsGreaterThan(512.0).And.IsLessThan(1024.0);

        // A world further east: the mark follows into the copy on screen.
        rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 1, rig.Host.Camera.Center.Y));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await IsAt(rig.On(rig.Atons.Set.Batch).Single(), at.X, at.Y);
    }

    // --- Snapshots ---------------------------------------------------------------------------

    [Test]
    public async Task A_Snapshot_Adds_Moves_And_Removes_By_Id()
    {
        var rig = new MarkRig();
        await rig.Atons.SetAtonsAsync([Aton(rig, "atons.a", 100, 100), Aton(rig, "atons.b", 200, 100), Aton(rig, "atons.c", 300, 100)]);
        rig.Bridge.Settle();

        // b moves and turns into a port mark, c leaves, d arrives; a later
        // entry with an id already in the snapshot wins.
        await rig.Atons.SetAtonsAsync([
            Aton(rig, "atons.a", 100, 100), Aton(rig, "atons.b", 250, 300, "Lateral", "Port"), Aton(rig, "atons.d", 400, 100),
            Aton(rig, "atons.d", 500, 500),
        ]);
        rig.Bridge.Settle();

        await Assert.That(rig.Atons.Set.Count).IsEqualTo(3);
        var at = rig.On(rig.Atons.Set.Batch);
        var sprites = rig.Sprites(rig.Atons.Set.Batch);
        await Assert.That(at.Length).IsEqualTo(3);
        int b = Array.FindIndex(at, p => Math.Abs(p.X - 250) < 1e-3);
        await IsAt(at[b], 250, 300);
        await Assert.That(sprites[b].Shape).IsEqualTo(SpriteShape.AtonPort);
        await Assert.That(at.Count(p => Math.Abs(p.X - 500) < 1e-3 && Math.Abs(p.Y - 500) < 1e-3)).IsEqualTo(1);
        await Assert.That(at.Any(p => Math.Abs(p.X - 300) < 1e-3 && Math.Abs(p.Y - 100) < 1e-3)).IsFalse();

        // An empty snapshot takes every mark off.
        await rig.Atons.SetAtonsAsync([]);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Atons.Set.Batch)).IsFalse();
    }

    [Test]
    public async Task Marks_Keep_Their_Order_And_A_Re_Push_With_Duplicate_Ids_Changes_Nothing()
    {
        var rig = new MarkRig();
        var snapshot = new[]
        {
            Aton(rig, "atons.a", 100, 100), Aton(rig, "atons.b", 200, 100), Aton(rig, "atons.c", 300, 100),
            Aton(rig, "atons.b", 250, 100),
        };
        await rig.Atons.SetAtonsAsync(snapshot);
        rig.Bridge.Settle();
        // In snapshot order, b at its later entry's place and turn (the
        // controllers never send a duplicate; the later entry wins).
        await Assert.That(rig.On(rig.Atons.Set.Batch).Select(p => Math.Round(p.X))).IsEquivalentTo([100.0, 300.0, 250.0],
            CollectionOrdering.Matching);

        await rig.Atons.SetAtonsAsync(snapshot);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        // a leaves, d arrives: the rest keep their order, the newest on top.
        await rig.Atons.SetAtonsAsync([Aton(rig, "atons.d", 50, 100), snapshot[2], snapshot[3]]);
        rig.Bridge.Settle();
        await Assert.That(rig.On(rig.Atons.Set.Batch).Select(p => Math.Round(p.X))).IsEquivalentTo([300.0, 250.0, 50.0],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Reset_Re_Push_Of_What_Is_Drawn_Changes_Nothing_And_Allocates_Nothing()
    {
        var rig = new MarkRig();
        var first = new AtonPayload[200];
        for (int i = 0; i < first.Length; i++) first[i] = Aton(rig, "atons." + i, 20 + i % 20 * 50, 20 + i / 20 * 70, name: "Mark " + i);
        await rig.Atons.SetAtonsAsync(first);
        rig.Bridge.Settle();

        // AtonLayerController.ResetAsync builds a new snapshot of equal
        // records; MarinePoiController's re-pushes the same array.
        var again = first.Select(a => a with { }).ToArray();
        rig.Bridge.ClearLog();
        await rig.Atons.SetAtonsAsync(again);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Bridge.RecordLog = false;
        long allocated = Allocations.MinOf(() =>
        {
            rig.Atons.SetAtonsAsync(again);
            rig.Atons.SetAtonsAsync(first);
        }, iterations: 10);

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        // The re-push names the new records: a popup reads the latest.
        var hit = rig.Host.HitTest(rig.Host.Camera.WorldToScreen(Projection.ToWorld(first[0].Lat, first[0].Lon)), PointerKind.Touch);
        await Assert.That(rig.Atons.TryResolveHit(hit, out var aton)).IsTrue();
        await Assert.That(ReferenceEquals(aton, first[0])).IsTrue();
    }

    [Test]
    public async Task A_Restored_Context_Draws_Every_Aton_Again_And_One_Pushed_While_It_Was_Lost()
    {
        var rig = new MarkRig();
        await rig.Atons.SetAtonsAsync([Aton(rig, "atons.a", 200, 200, name: "Alpha")]);
        rig.Bridge.Settle();

        rig.Bridge.LoseContext();
        await rig.Atons.SetAtonsAsync([Aton(rig, "atons.a", 200, 200, name: "Alpha"), Aton(rig, "atons.b", 600, 300, name: "Bravo")]);
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Log).Contains("upload " + rig.Atons.Set.Batch.Value);
        await Assert.That(rig.On(rig.Atons.Set.Batch).Length).IsEqualTo(2);
        await Assert.That(rig.Placed(rig.Atons.Set).Select(p => p.Text)).IsEquivalentTo(["Alpha", "Bravo"]);
    }

    [Test]
    public async Task A_New_Engine_Draws_The_Controllers_Push_After_Its_Reset()
    {
        // The page's reset path: a new engine, then the controller's
        // ResetAsync re-push of the store.
        var store = new AtonStore();
        var rig = new MarkRig();
        var (lat, lon) = rig.At(400, 300);
        store.Apply("atons.urn:mrn:imo:mmsi:992000001", "navigation.position",
            DeltaValue.FromPosition(lat, lon));
        store.Apply("atons.urn:mrn:imo:mmsi:992000001", "atonType", DeltaValue.FromElement(System.Text.Json.JsonDocument.Parse("""{"id":28,"name":"Isolated danger"}""").RootElement));
        store.Apply("atons.urn:mrn:imo:mmsi:992000001", "name", DeltaValue.FromString("Wreck"));
        var controller = new AtonLayerController(new GlAisAtons(rig.Atons), store);

        await controller.ResetAsync();
        rig.Bridge.Settle();

        await IsAt(rig.On(rig.Atons.Set.Batch).Single(), 400, 300);
        await Assert.That(rig.Sprites(rig.Atons.Set.Batch).Single().Shape).IsEqualTo(SpriteShape.AtonIsolatedDanger);
        await Assert.That(rig.Placed(rig.Atons.Set).Single().Text).IsEqualTo("Wreck");
    }

    // --- Visibility ----------------------------------------------------------------------------

    [Test]
    public async Task Hiding_Takes_The_Marks_Labels_And_Hits_Off_And_Showing_Brings_Them_Back_Without_A_Push()
    {
        var rig = new MarkRig();
        await rig.Atons.SetAtonsAsync([Aton(rig, "atons.a", 300, 300, name: "Alpha")]);
        rig.Bridge.Settle();
        await Assert.That(rig.Placed(rig.Atons.Set).Length).IsEqualTo(1);

        await rig.Atons.SetAtonsVisibleAsync(false);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Atons.Set.Batch)).IsFalse();
        await Assert.That(rig.Placed(rig.Atons.Set)).IsEmpty();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(300, 300), PointerKind.Touch).IsHit).IsFalse();
        // Hidden, the camera moves on; shown, the mark is where it belongs.
        rig.Pan(100, 50);
        rig.Bridge.Settle();

        await rig.Atons.SetAtonsVisibleAsync(true);
        // Shown, but not drawn yet: nothing to hit where it was before.
        await Assert.That(rig.Host.HitTest(new ScreenPoint(300, 300), PointerKind.Touch).IsHit).IsFalse();
        rig.Bridge.Settle();
        await IsAt(rig.On(rig.Atons.Set.Batch).Single(), 400, 350);
        await Assert.That(rig.Placed(rig.Atons.Set).Single().Text).IsEqualTo("Alpha");
        await Assert.That(rig.Host.HitTest(new ScreenPoint(400, 350), PointerKind.Touch).IsHit).IsTrue();
    }

    // --- Labels ------------------------------------------------------------------------------

    [Test]
    public async Task Named_Atons_Are_Labelled_From_Vessel_Name_Zoom_The_Danger_Marks_First()
    {
        var rig = new MarkRig(zoom: 11);
        await rig.Atons.SetAtonsAsync([
            // Near the centre, so all are on screen once zoomed in.
            Aton(rig, "atons.port", 450, 350, "Lateral", "Port", name: "Red 3"),
            Aton(rig, "atons.wreck", 560, 330, "IsolatedDanger", "None", name: "Wreck"),
            Aton(rig, "atons.anon", 480, 420, "Special", "None"),
            Aton(rig, "atons.west", 520, 450, "Cardinal", "West", name: "West Rock"),
        ]);
        rig.Bridge.Settle();
        ILabelSource source = rig.Atons.Set;

        // Under the vessel names' zoom nothing is offered; a buoy is never in
        // the Danger stage.
        await Assert.That(source.DangerCount).IsEqualTo(0);
        await Assert.That(source.LabelCandidates.Length).IsEqualTo(0);

        rig.Host.Camera.JumpTo(rig.Host.Camera.Center, MarkSet<AtonPayload>.MinLabelZoom, 0);
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That(source.DangerCount).IsEqualTo(0);
        var names = source.LabelCandidates.ToArray();
        // The nameless one offers its symbol, to keep names off it.
        await Assert.That(names.Select(c => c.Text)).IsEquivalentTo(["Wreck", "West Rock", "Red 3", ""], CollectionOrdering.Matching);
        await Assert.That(names[3].SymbolSizePx).IsEqualTo(AtonLayer.SizePx);
        foreach (var c in names[..3])
        {
            await Assert.That(c.Priority).IsEqualTo(LabelPriority.Aton);
            await Assert.That(c.Look).IsEqualTo(LabelLook.Name);
            await Assert.That(c.Align).IsEqualTo(LabelAlign.Right);
            await Assert.That(c.OffsetXPx).IsEqualTo(AtonLayer.SizePx / 2 + MarkSet<AtonPayload>.NameGapPx);
        }
        var placed = rig.Placed(rig.Atons.Set);
        await Assert.That(placed.Select(p => p.Text)).IsEquivalentTo(["Wreck", "West Rock", "Red 3"]);
        await Assert.That(placed.All(p => !p.IsPending && !p.HasLeader)).IsTrue();
        await Assert.That(rig.Has(rig.Atons.Set.Labels!.Labels)).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("Red 3")]
    public async Task No_Name_Covers_Another_Aton_Named_Or_Not(string? neighbour)
    {
        var rig = new MarkRig();
        await rig.Atons.SetAtonsAsync([
            Aton(rig, "atons.wreck", 400, 300, "IsolatedDanger", "None", name: "Wreck"),
            Aton(rig, "atons.near", 440, 300, "Lateral", "Port", name: neighbour),
        ]);
        rig.Bridge.Settle();

        string[] shown = neighbour is null ? [] : [neighbour];
        await Assert.That(rig.Placed(rig.Atons.Set).Select(p => p.Text)).IsEquivalentTo(shown);
    }

    [Test]
    public async Task An_Alarm_Label_Beside_A_Danger_Mark_Stays_Where_It_Asked()
    {
        // A CPA alarm in a buoyed channel: its chip over a cardinal is placed
        // where it asked, with no leader.
        var rig = new MarkRig();
        await rig.Atons.SetAtonsAsync([Aton(rig, "atons.north", 400, 300, "Cardinal", "North", name: "North Rock")]);
        var alarm = new FakeLabelSource(new LabelCandidate(1, rig.Host.Camera.ScreenToWorld(new ScreenPoint(400, 300)), 0, 0,
            LabelAlign.Center, LabelPriority.Danger, LabelLook.CpaDanger, "Freya\n0.1 nm", 0));
        rig.Host.AddLabelSource(alarm);
        rig.Bridge.Settle();

        var chip = rig.Placed(alarm).Single();
        await Assert.That(chip.HasLeader).IsFalse();
        await Assert.That(rig.Host.Labels!.InvalidCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_Danger_Marks_Name_Stays_Placed_As_The_Chart_Pans_By_Fractions_Of_A_Pixel()
    {
        var rig = new MarkRig();
        await rig.Atons.SetAtonsAsync([Aton(rig, "atons.wreck", 400, 300, "IsolatedDanger", "None", name: "Wreck")]);
        rig.Bridge.Settle();

        for (int i = 0; i < 200; i++)
        {
            rig.Pan(0.0137, 0.0071);
            rig.Bridge.Settle();
            await Assert.That(rig.Placed(rig.Atons.Set).Select(p => p.Text)).IsEquivalentTo(["Wreck"]).Because($"step {i}");
        }
    }

    [Test]
    public async Task The_Chart_Name_Switch_Hides_And_Restores_The_Names()
    {
        var rig = new MarkRig();
        await rig.Atons.SetAtonsAsync([Aton(rig, "atons.a", 300, 300, name: "Alpha")]);
        rig.Bridge.Settle();

        rig.Atons.SetNamesShown(false);
        rig.Bridge.Settle();
        await Assert.That(rig.Placed(rig.Atons.Set)).IsEmpty();
        // The marks stay.
        await Assert.That(rig.On(rig.Atons.Set.Batch).Length).IsEqualTo(1);

        rig.Atons.SetNamesShown(true);
        rig.Bridge.Settle();
        await Assert.That(rig.Placed(rig.Atons.Set).Single().Text).IsEqualTo("Alpha");
    }

    [Test]
    public async Task Names_Going_And_Coming_Back_Allocate_Nothing_And_Cross_Nothing()
    {
        // 100 named AtoNs, the chart's only labels: the name switch and a
        // zoom across the name zoom take every label off and bring it back.
        var rig = new MarkRig();
        var atons = new AtonPayload[100];
        for (int i = 0; i < atons.Length; i++)
            atons[i] = Aton(rig, $"atons.{i}", 40 + (i % 5) * 200, 20 + (i / 5) * 36, name: $"Buoy {i}");
        await rig.Atons.SetAtonsAsync(atons);
        rig.Bridge.Settle();
        int named = rig.Placed(rig.Atons.Set).Length;
        rig.Bridge.RecordLog = false;
        int measures = rig.Bridge.MeasureCalls, draws = rig.Bridge.LabelDrawCalls;
        double zoom = rig.Host.Camera.Zoom;

        long allocated = Allocations.MinOf(() =>
        {
            rig.Atons.SetNamesShown(false);
            rig.Bridge.Settle();
            rig.Atons.SetNamesShown(true);
            rig.Bridge.Settle();
            rig.Host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), OnaPlotter.Engine.Map.Ais.AisLabelCandidates.MinLabelZoom - 0.5);
            rig.Bridge.Settle();
            rig.Host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), zoom);
            rig.Bridge.Settle();
        }, warmUp: 30);

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(rig.Bridge.MeasureCalls).IsEqualTo(measures);
        await Assert.That(rig.Bridge.LabelDrawCalls).IsEqualTo(draws);
        await Assert.That(rig.Placed(rig.Atons.Set).Length).IsEqualTo(named);
        await Assert.That(named).IsGreaterThan(50);
    }

    // --- Hits --------------------------------------------------------------------------------

    [Test]
    public async Task A_Tap_On_An_Aton_Names_It_And_The_Mouse_Takes_Only_Its_Box()
    {
        var rig = new MarkRig();
        var aton = Aton(rig, "atons.a", 400, 300, name: "Alpha");
        await rig.Atons.SetAtonsAsync([aton]);
        // Not drawn yet: nothing to hit.
        await Assert.That(rig.Host.HitTest(new ScreenPoint(400, 300), PointerKind.Touch).IsHit).IsFalse();
        rig.Bridge.Settle();

        var hit = rig.Host.HitTest(new ScreenPoint(418, 300), PointerKind.Touch);
        await Assert.That(rig.Atons.TryResolveHit(hit, out var tapped)).IsTrue();
        await Assert.That(tapped).IsSameReferenceAs(aton);
        await Assert.That(hit.Target.Slot).IsEqualTo(SceneSlot.Icons);
        await Assert.That(hit.Target.Order).IsEqualTo(AtonLayer.Order);
        // The mouse takes the 28 px box plus its edge: 14 + 1 px from the centre.
        await Assert.That(rig.Host.HitTest(new ScreenPoint(414.5, 300), PointerKind.Mouse).IsHit).IsTrue();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(416, 300), PointerKind.Mouse).IsHit).IsFalse();
        // A finger gets the 44 px floor: 22 px from the centre.
        await Assert.That(rig.Host.HitTest(new ScreenPoint(423, 300), PointerKind.Touch).IsHit).IsFalse();

        // An AtoN that left resolves to nothing.
        await rig.Atons.SetAtonsAsync([]);
        await Assert.That(rig.Atons.TryResolveHit(hit, out _)).IsFalse();
        await Assert.That(rig.Atons.TryResolveHit(HitResult.Miss, out _)).IsFalse();
    }

    [Test]
    public async Task Hit_Tests_Pans_And_Frames_At_Rest_Allocate_Nothing()
    {
        var rig = new MarkRig();
        var atons = new AtonPayload[100];
        for (int i = 0; i < atons.Length; i++)
            atons[i] = Aton(rig, "atons." + i, 20 + i * 10, 100 + i % 7 * 80, i % 2 == 0 ? "Cardinal" : "Lateral", "Port", name: "M" + i);
        await rig.Atons.SetAtonsAsync(atons);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Bridge.RecordLog = false;
        long hits = Allocations.MinOf(() => rig.Host.HitTest(new ScreenPoint(505, 300), PointerKind.Touch), iterations: 100);
        double x = 0;
        long panning = Allocations.MinOf(() =>
        {
            x = x > 50 ? 0 : x + 1;
            rig.Pan(x > 25 ? 1 : -1, 0);
            rig.Bridge.Frame();
        }, iterations: 20);

        // Far pans (the origin moves, everything is written again) and a
        // trip a world round and back (world copies), each settled.
        var home = rig.Host.Camera.Center;
        int step = 0;
        long travelling = Allocations.MinOf(() =>
        {
            step = (step + 1) % 3;
            var at = step switch
            {
                0 => home,
                1 => new WorldPoint(home.X + 0.01, home.Y),
                _ => new WorldPoint(home.X + 1, home.Y),
            };
            rig.Host.MoveCamera(static (cam, a) => cam.JumpTo(a), at);
            rig.Bridge.Settle();
        }, iterations: 6);

        await Assert.That(hits).IsEqualTo(0L);
        await Assert.That(panning).IsEqualTo(0L);
        await Assert.That(travelling).IsEqualTo(0L);
    }

    [Test]
    public async Task A_Snapshot_Names_A_Mark_Only_By_Its_Own_Name()
    {
        // The popup's title falls back to the MMSI or "AtoN"; the chart's
        // label does not.
        var store = new AtonStore();
        store.Apply("atons.urn:mrn:imo:mmsi:992000001", "navigation.position", DeltaValue.FromPosition(54, 10));
        store.Apply("atons.urn:mrn:imo:mmsi:992000002", "navigation.position", DeltaValue.FromPosition(54, 10));
        store.Apply("atons.urn:mrn:imo:mmsi:992000002", "name", DeltaValue.FromString("Fairway"));

        var snapshot = AtonLayerController.BuildSnapshot(store.GetAtons());

        await Assert.That(snapshot.Single(a => a.Context.EndsWith('1')).Name).IsNull();
        await Assert.That(snapshot.Single(a => a.Context.EndsWith('2')).Name).IsEqualTo("Fairway");
    }

    // The AtoN calls of IMapAisJs on the layer, as GlAis forwards them.
    private sealed class GlAisAtons(AtonLayer layer) : OnaPlotter.Services.Js.IMapAisJs
    {
        public Task SetAtonsAsync(AtonPayload[] atons) => layer.SetAtonsAsync(atons);
        public Task SetAtonsVisibleAsync(bool visible) => layer.SetAtonsVisibleAsync(visible);
        public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update) => throw new NotSupportedException();
        public Task SetAisLabelsVisibleAsync(bool visible) => throw new NotSupportedException();
        public Task SetOwnMmsiAsync(string mmsi) => throw new NotSupportedException();
        public Task SetOwnCallsignAsync(string callsign) => throw new NotSupportedException();
        public Task SetHarborModeAsync(bool enabled) => throw new NotSupportedException();
        public Task<bool> FocusVesselAsync(string context) => throw new NotSupportedException();
    }
}
