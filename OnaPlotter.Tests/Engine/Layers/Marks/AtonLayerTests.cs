using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine.Facades;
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
using static OnaPlotter.Tests.Engine.ScreenAssert;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Engine.Layers.Marks;

/// <summary>
/// <see cref="AtonLayer"/> through <see cref="FakeGlBridge"/>: the aids to
/// navigation on the chart. Every catalog kind has its symbol, a snapshot is
/// diffed by id (an equal one costs nothing), hiding
/// keeps the set, a danger mark's name ranks first but never pushes an alarm
/// label aside, and a tap names the AtoN.
/// </summary>
public class AtonLayerTests
{
    private static AtonPayload Aton(MarkRig rig, string context, double x, double y, AtonSymbol symbol = AtonSymbol.Cardinal,
        AtonSide side = AtonSide.North, bool isVirtual = false, string? name = null)
    {
        var (lat, lon) = rig.At(x, y);
        return new AtonPayload(context, lat, lon, symbol, side, isVirtual, name ?? context, null, null, name);
    }

    // --- Symbols -------------------------------------------------------------------------------

    [Test]
    public async Task Every_Catalog_Kind_Has_Its_Own_Symbol_In_The_Atlas_Real_And_Virtual()
    {
        var rig = new MarkRig();
        // A type id of every symbol, and none.
        int?[] codes = [-1, 9, 10, 11, 12, 13, 14, 17, 18, 19, 99, null];
        var shapes = new Dictionary<(AtonSymbol, AtonSide), SpriteShape>();
        foreach (var code in codes)
        {
            var info = Lookup(code);
            shapes[(info.Symbol, info.Side)] = AtonLayer.ShapeOf(info.Symbol, info.Side, regionB: false);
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
        await Assert.That(shapes.Keys.Select(k => k.Item1).Distinct()).IsEquivalentTo(Enum.GetValues<AtonSymbol>());
        // A mark that must have a side, without one.
        await Assert.That(AtonLayer.ShapeOf(AtonSymbol.Cardinal, AtonSide.None, false)).IsEqualTo(SpriteShape.AtonUnknown);
        await Assert.That(AtonLayer.ShapeOf(AtonSymbol.Lateral, AtonSide.None, false)).IsEqualTo(SpriteShape.AtonUnknown);

        // Each is in the atlas before any AtoN arrives, real and virtual (the
        // base station is never dashed), 28 px.
        var built = new HashSet<(SpriteShape, double, SpriteVariant)>();
        for (int i = 0; i < rig.Bridge.AtlasSprites.Length; i += SpriteSpec.Stride)
            built.Add(((SpriteShape)rig.Bridge.AtlasSprites[i], rig.Bridge.AtlasSprites[i + 1], (SpriteVariant)rig.Bridge.AtlasSprites[i + 5]));
        foreach (var shape in shapes.Values.Append(SpriteShape.AtonPortB).Append(SpriteShape.AtonStarboardB))
        {
            await Assert.That(built).Contains((shape, (double)AtonLayer.SizePx, SpriteVariant.Target));
            if (shape == SpriteShape.AtonBaseStation)
                await Assert.That(built).DoesNotContain((shape, (double)AtonLayer.SizePx, SpriteVariant.Virtual));
            else await Assert.That(built).Contains((shape, (double)AtonLayer.SizePx, SpriteVariant.Virtual));
        }
    }

    [Test]
    public async Task Region_B_Changes_The_Lateral_Marks_Only()
    {
        foreach (var symbol in Enum.GetValues<AtonSymbol>())
            foreach (var side in Enum.GetValues<AtonSide>())
            {
                var a = AtonLayer.ShapeOf(symbol, side, regionB: false);
                await Assert.That(AtonLayer.ShapeOf(symbol, side, regionB: true)).IsEqualTo(a switch
                {
                    SpriteShape.AtonPort => SpriteShape.AtonPortB,
                    SpriteShape.AtonStarboard => SpriteShape.AtonStarboardB,
                    _ => a,
                });
            }
    }

    [Test]
    public async Task An_Aton_Is_Its_Symbol_Where_The_Server_Puts_It_Dashed_When_Virtual()
    {
        var rig = new MarkRig();
        rig.Atons.SetAtons([
            Aton(rig, "atons.n", 300, 200),
            Aton(rig, "atons.v", 600, 400, AtonSymbol.IsolatedDanger, AtonSide.None, isVirtual: true),
        ]);

        // Drawn in the frame the snapshot arrives.
        rig.Bridge.Frame();

        var batch = rig.Atons.Set.Batch;
        var at = rig.QuadPoints(batch);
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

        rig.Atons.SetAtons([new AtonPayload("atons.x", lat, lon, AtonSymbol.Special, AtonSide.None, false, "X", null, null)]);

        await Assert.That(rig.Atons.Set.Count).IsEqualTo(0);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task An_Aton_Is_Drawn_In_The_World_Copy_On_Screen_As_The_Camera_Goes_Round()
    {
        var rig = new MarkRig();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(MarkRig.Lat, 179.999), 16, 0), 0);
        rig.Atons.SetAtons([new AtonPayload("atons.d", MarkRig.Lat, -179.999, AtonSymbol.SafeWater, AtonSide.None, false, "D", null, null)]);
        rig.Bridge.Frame();
        var at = rig.QuadPoints(rig.Atons.Set.Batch).Single();
        await Assert.That(at.X).IsGreaterThan(512.0).And.IsLessThan(1024.0);

        // A world further east: the mark follows into the copy on screen.
        rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 1, rig.Host.Camera.Center.Y));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await IsAt(rig.QuadPoints(rig.Atons.Set.Batch).Single(), at.X, at.Y);
    }

    // The whole world fits the screen: a pan brings the date line into view
    // without moving far enough for a new origin.
    [Test]
    public async Task A_Pan_Past_The_Date_Line_Draws_An_Aton_On_The_Side_In_View()
    {
        var rig = new MarkRig(zoom: 2);
        rig.Host.MoveCamera(static (cam, p) => cam.JumpTo(p), Projection.ToWorld(0, 0));
        rig.Atons.SetAtons([Fixed("atons.near", 10), Fixed("atons.far", -150)]);
        rig.Bridge.Settle();
        var origin = rig.Bridge.Batches[rig.Atons.Set.Batch.Value].Origin;

        // Still on this side.
        rig.Host.MoveCamera(static (cam, p) => cam.JumpTo(p), Projection.ToWorld(0, 1));
        rig.Bridge.Settle();
        await FarIsAt(-150);

        rig.Host.MoveCamera(static (cam, p) => cam.JumpTo(p), Projection.ToWorld(0, 120));
        rig.Bridge.Settle();

        await FarIsAt(210);
        await Assert.That(rig.Bridge.Batches[rig.Atons.Set.Batch.Value].Origin).IsEqualTo(origin);

        async Task FarIsAt(double lon) => await Assert.That(rig.QuadPoints(rig.Atons.Set.Batch)[1].X)
            .IsEqualTo(rig.Camera.WorldToScreen(Projection.ToWorld(0, lon)).X).Within(0.1);

        static AtonPayload Fixed(string id, double lon) =>
            new(id, 0, lon, AtonSymbol.SafeWater, AtonSide.None, false, id, null, null);
    }

    [Test]
    public async Task A_Restored_Gpu_Without_Room_For_The_Symbol_Shows_No_Aton_And_Takes_No_Tap_On_It()
    {
        var rig = new MarkRig();
        rig.Atons.SetAtons([Aton(rig, "atons.a", 500, 300)]);
        rig.Bridge.Settle();
        CappedPacking.On(rig.Host.Atlas, 0);
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();

        await Assert.That(rig.Has(rig.Atons.Set.Batch)).IsFalse();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(500, 300), PointerKind.Touch).IsHit).IsFalse();
        // Nor does a pan to where another world copy may show.
        rig.Pan(100, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Atons.Set.Batch)).IsFalse();
    }

    // --- Snapshots ---------------------------------------------------------------------------

    [Test]
    public async Task A_Snapshot_Adds_Moves_And_Removes_By_Id()
    {
        var rig = new MarkRig();
        rig.Atons.SetAtons([Aton(rig, "atons.a", 100, 100), Aton(rig, "atons.b", 200, 100), Aton(rig, "atons.c", 300, 100)]);
        rig.Bridge.Settle();

        // b moves and turns into a port mark, c leaves, d arrives; a later
        // entry with an id already in the snapshot wins.
        rig.Atons.SetAtons([
            Aton(rig, "atons.a", 100, 100), Aton(rig, "atons.b", 250, 300, AtonSymbol.Lateral, AtonSide.Port), Aton(rig, "atons.d", 400, 100),
            Aton(rig, "atons.d", 500, 500),
        ]);
        rig.Bridge.Settle();

        await Assert.That(rig.Atons.Set.Count).IsEqualTo(3);
        var at = rig.QuadPoints(rig.Atons.Set.Batch);
        var sprites = rig.Sprites(rig.Atons.Set.Batch);
        await Assert.That(at.Length).IsEqualTo(3);
        int b = Array.FindIndex(at, p => Math.Abs(p.X - 250) < 1e-3);
        await IsAt(at[b], 250, 300);
        await Assert.That(sprites[b].Shape).IsEqualTo(SpriteShape.AtonPort);
        await Assert.That(at.Count(p => Math.Abs(p.X - 500) < 1e-3 && Math.Abs(p.Y - 500) < 1e-3)).IsEqualTo(1);
        await Assert.That(at.Any(p => Math.Abs(p.X - 300) < 1e-3 && Math.Abs(p.Y - 100) < 1e-3)).IsFalse();

        // An empty snapshot takes every mark off.
        rig.Atons.SetAtons([]);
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
        rig.Atons.SetAtons(snapshot);
        rig.Bridge.Settle();
        // In snapshot order, b at its later entry's place and turn (the
        // controllers never send a duplicate; the later entry wins).
        await Assert.That(rig.QuadPoints(rig.Atons.Set.Batch).Select(p => Math.Round(p.X))).IsEquivalentTo([100.0, 300.0, 250.0],
            CollectionOrdering.Matching);

        rig.Atons.SetAtons(snapshot);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        // a leaves, d arrives: the rest keep their order, the newest on top.
        rig.Atons.SetAtons([Aton(rig, "atons.d", 50, 100), snapshot[2], snapshot[3]]);
        rig.Bridge.Settle();
        await Assert.That(rig.QuadPoints(rig.Atons.Set.Batch).Select(p => Math.Round(p.X))).IsEquivalentTo([300.0, 250.0, 50.0],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Push_Of_What_Is_Drawn_Changes_Nothing()
    {
        var rig = new MarkRig();
        var first = new AtonPayload[200];
        for (int i = 0; i < first.Length; i++) first[i] = Aton(rig, "atons." + i, 20 + i % 20 * 50, 20 + i / 20 * 70, name: "Mark " + i);
        rig.Atons.SetAtons(first);
        rig.Bridge.Settle();

        // AtonLayerController sends every AtoN again when one changes.
        var again = first.Select(a => a with { }).ToArray();
        rig.Bridge.ClearLog();
        rig.Atons.SetAtons(again);
        rig.Atons.SetAtons(first);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        // The set holds the new records: a popup reads the latest.
        var hit = rig.Host.HitTest(rig.Host.Camera.WorldToScreen(Projection.ToWorld(first[0].Lat, first[0].Lon)), PointerKind.Touch);
        await Assert.That(rig.Atons.TryResolveHit(hit, out var aton)).IsTrue();
        await Assert.That(ReferenceEquals(aton, first[0])).IsTrue();
    }

    [Test]
    public async Task A_Restored_Context_Draws_Every_Aton_Again_And_One_Pushed_While_It_Was_Lost()
    {
        var rig = new MarkRig();
        rig.Atons.SetAtons([Aton(rig, "atons.a", 200, 200, name: "Alpha")]);
        rig.Bridge.Settle();

        rig.Bridge.LoseContext();
        rig.Atons.SetAtons([Aton(rig, "atons.a", 200, 200, name: "Alpha"), Aton(rig, "atons.b", 600, 300, name: "Bravo")]);
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Log).Contains("upload " + rig.Atons.Set.Batch.Value);
        await Assert.That(rig.QuadPoints(rig.Atons.Set.Batch).Length).IsEqualTo(2);
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Select(p => p.Text)).IsEquivalentTo(["Alpha", "Bravo"]);
    }

    [Test]
    public async Task The_Controllers_Push_Is_Drawn()
    {
        var store = TestAis.Atons();
        var rig = new MarkRig();
        var (lat, lon) = rig.At(400, 300);
        store.Apply("atons.urn:mrn:imo:mmsi:992000001", "navigation.position",
            DeltaValue.FromPosition(lat, lon));
        store.Apply("atons.urn:mrn:imo:mmsi:992000001", "atonType", DeltaValue.FromElement(System.Text.Json.JsonDocument.Parse("""{"id":28,"name":"Isolated danger"}""").RootElement));
        store.Apply("atons.urn:mrn:imo:mmsi:992000001", "name", DeltaValue.FromString("Wreck"));
        var controller = new AtonLayerController(new FakeMapLayers(MapLayers.Silent with { Aton = rig.Atons }), store, NullLogger<AtonLayerController>.Instance);

        controller.Push();
        rig.Bridge.Settle();

        await IsAt(rig.QuadPoints(rig.Atons.Set.Batch).Single(), 400, 300);
        await Assert.That(rig.Sprites(rig.Atons.Set.Batch).Single().Shape).IsEqualTo(SpriteShape.AtonIsolatedDanger);
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Single().Text).IsEqualTo("Wreck");
    }

    [Test]
    [Arguments(40.5, -74.0, 24, SpriteShape.AtonPortB)] // New York
    [Arguments(40.5, -74.0, 25, SpriteShape.AtonStarboardB)]
    [Arguments(53.9, 8.7, 24, SpriteShape.AtonPort)] // the Elbe
    [Arguments(53.9, 8.7, 25, SpriteShape.AtonStarboard)]
    public async Task A_Lateral_Mark_Has_The_Colour_Of_Where_It_Lies(double lat, double lon, int type, SpriteShape shape)
    {
        var store = TestAis.Atons();
        const string mark = "atons.urn:mrn:imo:mmsi:992000001";
        store.Apply(mark, "navigation.position", DeltaValue.FromPosition(lat, lon));
        store.Apply(mark, "atonType", DeltaValue.FromNumber(type));
        var rig = new MarkRig();
        rig.Host.MoveCamera(static (cam, to) => cam.JumpTo(to), Projection.ToWorld(lat, lon));

        rig.Atons.SetAtons(AtonLayerController.BuildSnapshot(store.GetAtons()));
        rig.Bridge.Settle();

        await Assert.That(rig.Sprites(rig.Atons.Set.Batch).Single().Shape).IsEqualTo(shape);
    }

    // --- Visibility ----------------------------------------------------------------------------

    [Test]
    public async Task Hiding_Takes_The_Marks_Labels_And_Hits_Off_And_Showing_Brings_Them_Back_Without_A_Push()
    {
        var rig = new MarkRig();
        rig.Atons.SetAtons([Aton(rig, "atons.a", 300, 300, name: "Alpha")]);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Length).IsEqualTo(1);

        rig.Atons.SetAtonsVisible(false);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Atons.Set.Batch)).IsFalse();
        await Assert.That(rig.PlacedFor(rig.Atons.Set)).IsEmpty();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(300, 300), PointerKind.Touch).IsHit).IsFalse();
        // Hidden, the camera moves on; shown, the mark is where it belongs.
        rig.Pan(100, 50);
        rig.Bridge.Settle();

        rig.Atons.SetAtonsVisible(true);
        // Shown, but not drawn yet: nothing to hit where it was before.
        await Assert.That(rig.Host.HitTest(new ScreenPoint(300, 300), PointerKind.Touch).IsHit).IsFalse();
        rig.Bridge.Settle();
        await IsAt(rig.QuadPoints(rig.Atons.Set.Batch).Single(), 400, 350);
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Single().Text).IsEqualTo("Alpha");
        await Assert.That(rig.Host.HitTest(new ScreenPoint(400, 350), PointerKind.Touch).IsHit).IsTrue();
    }

    // --- Labels ------------------------------------------------------------------------------

    [Test]
    public async Task Named_Atons_Are_Labelled_From_Vessel_Name_Zoom_The_Danger_Marks_First()
    {
        var rig = new MarkRig(zoom: 11);
        rig.Atons.SetAtons([
            // Near the centre, so all are on screen once zoomed in.
            Aton(rig, "atons.port", 450, 350, AtonSymbol.Lateral, AtonSide.Port, name: "Red 3"),
            Aton(rig, "atons.wreck", 560, 330, AtonSymbol.IsolatedDanger, AtonSide.None, name: "Wreck"),
            Aton(rig, "atons.anon", 480, 420, AtonSymbol.Special, AtonSide.None),
            Aton(rig, "atons.west", 520, 450, AtonSymbol.Cardinal, AtonSide.West, name: "West Rock"),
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
        var placed = rig.PlacedFor(rig.Atons.Set);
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
        rig.Atons.SetAtons([
            Aton(rig, "atons.wreck", 400, 300, AtonSymbol.IsolatedDanger, AtonSide.None, name: "Wreck"),
            Aton(rig, "atons.near", 440, 300, AtonSymbol.Lateral, AtonSide.Port, name: neighbour),
        ]);
        rig.Bridge.Settle();

        string[] shown = neighbour is null ? [] : [neighbour];
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Select(p => p.Text)).IsEquivalentTo(shown);
    }

    [Test]
    public async Task An_Alarm_Label_Beside_A_Danger_Mark_Stays_Where_It_Asked()
    {
        // A CPA alarm in a buoyed channel: its chip over a cardinal is placed
        // where it asked, with no leader.
        var rig = new MarkRig();
        rig.Atons.SetAtons([Aton(rig, "atons.north", 400, 300, AtonSymbol.Cardinal, AtonSide.North, name: "North Rock")]);
        var alarm = new FakeLabelSource(new LabelCandidate(1, rig.Host.Camera.ScreenToWorld(new ScreenPoint(400, 300)), 0, 0,
            LabelAlign.Center, LabelPriority.Danger, LabelLook.CpaDanger, "Freya\n0.1 nm", 0));
        rig.Host.AddLabelSource(alarm);
        rig.Bridge.Settle();

        var chip = rig.PlacedFor(alarm).Single();
        await Assert.That(chip.HasLeader).IsFalse();
        await Assert.That(rig.Host.Labels!.InvalidCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_Danger_Marks_Name_Stays_Placed_As_The_Chart_Pans_By_Fractions_Of_A_Pixel()
    {
        var rig = new MarkRig();
        rig.Atons.SetAtons([Aton(rig, "atons.wreck", 400, 300, AtonSymbol.IsolatedDanger, AtonSide.None, name: "Wreck")]);
        rig.Bridge.Settle();

        for (int i = 0; i < 200; i++)
        {
            rig.Pan(0.0137, 0.0071);
            rig.Bridge.Settle();
            await Assert.That(rig.PlacedFor(rig.Atons.Set).Select(p => p.Text)).IsEquivalentTo(["Wreck"]).Because($"step {i}");
        }
    }

    [Test]
    public async Task The_Chart_Name_Switch_Hides_And_Restores_The_Names()
    {
        var rig = new MarkRig();
        rig.Atons.SetAtons([Aton(rig, "atons.a", 300, 300, name: "Alpha")]);
        rig.Bridge.Settle();

        rig.Atons.SetNamesShown(false);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.Atons.Set)).IsEmpty();
        // The marks stay.
        await Assert.That(rig.QuadPoints(rig.Atons.Set.Batch).Length).IsEqualTo(1);

        rig.Atons.SetNamesShown(true);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Single().Text).IsEqualTo("Alpha");
    }

    [Test]
    public async Task Names_Going_And_Coming_Back_Cross_Nothing()
    {
        // 100 named AtoNs, the chart's only labels: the name switch and a
        // zoom across the name zoom take every label off and bring it back.
        var rig = new MarkRig();
        var atons = new AtonPayload[100];
        for (int i = 0; i < atons.Length; i++)
            atons[i] = Aton(rig, $"atons.{i}", 40 + (i % 5) * 200, 20 + (i / 5) * 36, name: $"Buoy {i}");
        rig.Atons.SetAtons(atons);
        rig.Bridge.Settle();
        int named = rig.PlacedFor(rig.Atons.Set).Length;
        int measures = rig.Bridge.MeasureCalls, draws = rig.Bridge.LabelDrawCalls;
        double zoom = rig.Host.Camera.Zoom;

        rig.Atons.SetNamesShown(false);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Length).IsEqualTo(0);
        rig.Atons.SetNamesShown(true);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Length).IsEqualTo(named);
        rig.Host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), OnaPlotter.Engine.Map.Ais.AisLabelCandidates.MinLabelZoom - 0.5);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Length).IsEqualTo(0);
        rig.Host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), zoom);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.MeasureCalls).IsEqualTo(measures);
        await Assert.That(rig.Bridge.LabelDrawCalls).IsEqualTo(draws);
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Length).IsEqualTo(named);
        await Assert.That(named).IsGreaterThan(50);
    }

    // --- Hits --------------------------------------------------------------------------------

    [Test]
    public async Task A_Tap_On_An_Aton_Names_It_And_The_Mouse_Takes_Only_Its_Box()
    {
        var rig = new MarkRig();
        var aton = Aton(rig, "atons.a", 400, 300, name: "Alpha");
        rig.Atons.SetAtons([aton]);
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
        rig.Atons.SetAtons([]);
        await Assert.That(rig.Atons.TryResolveHit(hit, out _)).IsFalse();
        await Assert.That(rig.Atons.TryResolveHit(HitResult.Miss, out _)).IsFalse();
    }

    [Test]
    public async Task Of_Overlapping_Atons_A_Tap_Opens_The_One_Drawn_On_Top()
    {
        var rig = new MarkRig();
        // The mouse inside both boxes: the last of the snapshot is on top.
        AtonPayload Under(double x) => rig.Atons.TryResolveHit(rig.Host.HitTest(new ScreenPoint(x, 300), PointerKind.Mouse), out var on)
            ? on : throw new InvalidOperationException($"nothing at {x}");
        var a = Aton(rig, "atons.a", 396, 300);
        var b = Aton(rig, "atons.b", 404, 300);
        rig.Atons.SetAtons([a, b]);
        rig.Bridge.Settle();
        await Assert.That(Under(400)).IsSameReferenceAs(b);

        // Two added together over each other, then one over an old one.
        var c = Aton(rig, "atons.c", 596, 300);
        var d = Aton(rig, "atons.d", 604, 300);
        rig.Atons.SetAtons([a, b, c, d]);
        rig.Bridge.Settle();
        await Assert.That(Under(600)).IsSameReferenceAs(d);

        var e = Aton(rig, "atons.e", 400, 300);
        rig.Atons.SetAtons([e, a, b, c, d]);
        rig.Bridge.Settle();
        await Assert.That(Under(400)).IsSameReferenceAs(e);
    }

    [Test]
    public async Task A_Snapshot_Names_A_Mark_Only_By_Its_Own_Name()
    {
        // The popup's title falls back to the MMSI or "AtoN"; the chart's
        // label does not.
        var store = TestAis.Atons();
        store.Apply("atons.urn:mrn:imo:mmsi:992000001", "navigation.position", DeltaValue.FromPosition(54, 10));
        store.Apply("atons.urn:mrn:imo:mmsi:992000002", "navigation.position", DeltaValue.FromPosition(54, 10));
        store.Apply("atons.urn:mrn:imo:mmsi:992000002", "name", DeltaValue.FromString("Fairway"));

        var snapshot = AtonLayerController.BuildSnapshot(store.GetAtons());

        await Assert.That(snapshot.Single(a => a.Context.EndsWith('1')).Name).IsNull();
        await Assert.That(snapshot.Single(a => a.Context.EndsWith('2')).Name).IsEqualTo("Fairway");
    }

    [Test]
    public async Task Disposed_It_Leaves_Nothing_On_The_Chart()
    {
        var rig = new MarkRig();
        int handles = rig.Host.Scene.HandleCount, sources = rig.Host.Labels!.SourceCount;
        var layer = new AtonLayer(rig.Host, rig.Glyphs);
        layer.SetAtons([Aton(rig, "atons.a", 400, 300, name: "A")]);
        rig.Bridge.Settle();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(400, 300), PointerKind.Touch).IsHit).IsTrue();

        layer.Dispose();
        rig.Bridge.Settle();

        await Assert.That(rig.Host.HitTest(new ScreenPoint(400, 300), PointerKind.Touch).IsHit).IsFalse();
        await Assert.That((rig.Host.Scene.HandleCount, rig.Host.Labels!.SourceCount)).IsEqualTo((handles, sources));
    }
}
