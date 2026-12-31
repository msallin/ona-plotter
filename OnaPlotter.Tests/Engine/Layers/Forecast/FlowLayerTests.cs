using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Forecast;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.ScreenAssert;

namespace OnaPlotter.Tests.Engine.Layers.Forecast;

/// <summary>
/// <see cref="FlowLayer"/> with the wind's look (<see cref="WindBarbs"/>)
/// through <see cref="FakeGlBridge"/>: the barb of each speed, the side its
/// feathers are on, where it stands and how it is turned, and what a push
/// and a change of theme make it draw again.
/// </summary>
public class FlowLayerTests
{
    private const double Lat = 54.3, Lon = 10.1;

    private sealed class Rig : ChartRig
    {
        public override GlEngineHost Host { get; }
        public FlowLayer Wind { get; }

        public Rig(double lat = Lat, double lon = Lon)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                NullLogger<Rig>.Instance, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(lat, lon), 9, 0);
            Wind = new FlowLayer(Host, WindBarbs.Look, FlowLayer.WindOrder);
            Bridge.Settle();
        }

        public void Show(params FlowSymbol[] symbols)
        {
            Wind.Set(symbols);
            Bridge.Settle();
        }

        /// <summary>Whether the sprite of a quad is drawn left for right.</summary>
        public bool Mirrored(int i = 0) => Quad(Wind.Batch, i) is var q && q[QuadRecord.U0] > q[QuadRecord.U1];

        public SpriteShape Shape(int i = 0)
        {
            var q = Quad(Wind.Batch, i);
            if (Mirrored(i)) q[QuadRecord.U0] = q[QuadRecord.U1];
            return (SpriteShape)SpriteSpecOf(q)[0];
        }
    }

    private static float Ms(double knots) => (float)(knots / Unit.MsToKnots);

    [Test]
    [Arguments(0, 0)]
    [Arguments(2.4, 0)]
    [Arguments(2.6, 5)]
    [Arguments(7.4, 5)]
    [Arguments(7.6, 10)]
    [Arguments(47.6, 50)]
    [Arguments(97.6, 100)]
    [Arguments(102.6, 100)]
    [Arguments(250, 100)]
    public async Task A_Barb_Is_The_Nearest_Five_Knots(double knots, int barb) =>
        await Assert.That(WindBarbs.ShapeFor(Ms(knots))).IsEqualTo(SpriteShape.WindBarb0 + barb / WindBarbs.StepKn);

    [Test]
    [Arguments(54.3, false)]
    [Arguments(0.0, false)]
    [Arguments(-33.9, true)]
    public async Task A_Barb_Stands_On_Its_Position_And_Points_To_Where_The_Wind_Comes_From(double lat, bool mirrored)
    {
        var rig = new Rig(lat);

        rig.Show(new FlowSymbol(lat, Lon, Ms(15), 1.25f));

        var q = rig.Quad(rig.Wind.Batch);
        await IsAt(rig.QuadAt(rig.Wind.Batch), rig.Camera.WorldToScreen(Projection.ToWorld(lat, Lon)));
        await Assert.That(rig.Shape()).IsEqualTo(SpriteShape.WindBarb0 + 3);
        await Assert.That(rig.Mirrored()).IsEqualTo(mirrored);
        // Turned about the foot of the staff, from true north on a turned chart too.
        await Assert.That(q[QuadRecord.OffsetY] + q[QuadRecord.OffsetH] / 2).IsEqualTo(-WindBarbs.FootPx);
        await Assert.That((q[QuadRecord.Rotation], q[QuadRecord.NorthUp])).IsEqualTo((1.25f, 1f));
        await Assert.That(rig.Bridge.Batches[rig.Wind.Batch.Value].Slot).IsEqualTo(SceneSlot.Forecast);
    }

    [Test]
    public async Task A_Calm_Needs_No_Direction_And_A_Wind_Does()
    {
        var rig = new Rig();

        rig.Show(
            new FlowSymbol(Lat, Lon, Ms(10), float.NaN),
            new FlowSymbol(double.NaN, Lon, Ms(10), 1),
            new FlowSymbol(Lat, double.PositiveInfinity, Ms(10), 1),
            new FlowSymbol(Lat, Lon, float.NaN, 1),
            new FlowSymbol(Lat, Lon, Ms(1), float.NaN));

        await Assert.That(rig.Quads(rig.Wind.Batch)).IsEqualTo(1);
        await Assert.That(rig.Shape()).IsEqualTo(SpriteShape.WindBarb0);
        // The ring is centred on the position.
        var q = rig.Quad(rig.Wind.Batch);
        await Assert.That(rig.SpriteSpecOf(q)[1]).IsEqualTo(40);
        await Assert.That(q[QuadRecord.OffsetY]).IsEqualTo(-q[QuadRecord.OffsetH] / 2);
    }

    [Test]
    public async Task Another_Hour_Replaces_The_Barbs_And_An_Equal_One_Draws_Nothing()
    {
        var rig = new Rig();
        var symbols = new List<FlowSymbol> { new(Lat, Lon, Ms(10), 1), new(Lat + 0.1, Lon, Ms(20), 2) };
        rig.Wind.Set(symbols);
        rig.Bridge.Settle();

        rig.Wind.Set(symbols);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        symbols[1] = symbols[1] with { SpeedMs = Ms(30) };
        rig.Wind.Set(symbols);
        rig.Bridge.Settle();
        await Assert.That((rig.Shape(0), rig.Shape(1))).IsEqualTo((SpriteShape.WindBarb0 + 2, SpriteShape.WindBarb0 + 6));

        // The same barb somewhere else.
        symbols[1] = symbols[1] with { Lon = Lon + 0.1 };
        rig.Wind.Set(symbols);
        rig.Bridge.Settle();
        await IsAt(rig.QuadAt(rig.Wind.Batch, 1), rig.Camera.WorldToScreen(Projection.ToWorld(Lat + 0.1, Lon + 0.1)));
        symbols[1] = symbols[1] with { Lon = Lon };

        symbols.RemoveAt(0);
        rig.Wind.Set(symbols);
        rig.Bridge.Settle();
        await Assert.That(rig.Quads(rig.Wind.Batch)).IsEqualTo(1);
        await IsAt(rig.QuadAt(rig.Wind.Batch), rig.Camera.WorldToScreen(Projection.ToWorld(Lat + 0.1, Lon)));

        rig.Wind.Clear();
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Wind.Batch)).IsFalse();
    }

    [Test]
    public async Task A_Speed_The_Barb_Does_Not_Show_Changes_The_Symbols_Only()
    {
        var rig = new Rig();
        rig.Show(new FlowSymbol(Lat, Lon, Ms(10), 1));
        var (marks, symbols) = (rig.Wind.MarksVersion, rig.Wind.SymbolsVersion);

        rig.Wind.Set([new FlowSymbol(Lat, Lon, Ms(11), 1)]);

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Wind.MarksVersion).IsEqualTo(marks);
        await Assert.That(rig.Wind.SymbolsVersion).IsGreaterThan(symbols);
        await Assert.That(rig.Wind.SymbolAt(0).SpeedMs).IsEqualTo(Ms(11));
    }

    [Test]
    public async Task Barbs_On_Both_Sides_Of_The_Antimeridian_Are_Where_The_Camera_Looks()
    {
        var rig = new Rig(lon: 179.9);
        rig.Show(new FlowSymbol(Lat, 179.8, Ms(10), 1), new FlowSymbol(Lat, -179.8, Ms(10), 1));
        double Distance() => rig.QuadAt(rig.Wind.Batch, 1).X - rig.QuadAt(rig.Wind.Batch, 0).X;
        double apart = rig.Camera.WorldToScreen(Projection.ToWorld(Lat, 0.4)).X - rig.Camera.WorldToScreen(Projection.ToWorld(Lat, 0)).X;
        await Assert.That(Distance()).IsEqualTo(apart).Within(0.1);

        // The camera goes on in the other world copy.
        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(Lat, -179.9));
        rig.Bridge.Settle();

        await Assert.That(Distance()).IsEqualTo(apart).Within(0.1);
        await Assert.That(rig.QuadAt(rig.Wind.Batch).X).IsBetween(0, rig.Camera.ViewportWidth);
    }

    [Test]
    public async Task On_A_Chart_Of_The_Whole_World_A_Barb_Goes_To_The_Copy_Nearer_The_Middle()
    {
        var rig = new Rig();
        Look(0.45);
        rig.Show(new FlowSymbol(0, -180, Ms(10), 1), new FlowSymbol(0, 0, Ms(10), 1));
        var before = At();

        // Less than half a world on: only the first has another copy nearer.
        Look(0.55);

        var after = At();
        double world = rig.Camera.Scale;
        await Assert.That(after.First - before.First).IsEqualTo(0.9 * world).Within(0.1);
        await Assert.That(after.Second - before.Second).IsEqualTo(-0.1 * world).Within(0.1);

        // On by a little, none has.
        Look(0.56);
        await Assert.That(At().First - after.First).IsEqualTo(-0.01 * world).Within(0.1);

        // A screen's worth of barbs follows a pan that changes no copy.
        rig.Show([.. Enumerable.Range(0, 16).Select(i => new FlowSymbol(i, 0, Ms(10), 1))]);
        double first = rig.QuadAt(rig.Wind.Batch).X;
        Look(0.561);
        await Assert.That(rig.QuadAt(rig.Wind.Batch).X - first).IsEqualTo(-0.001 * world).Within(0.1);
        Look(0.56);

        // A lone barb changes its copy just the same.
        rig.Show(new FlowSymbol(0, -180, Ms(10), 1));
        double one = rig.QuadAt(rig.Wind.Batch).X;
        Look(0.45);
        await Assert.That(rig.QuadAt(rig.Wind.Batch).X - one).IsEqualTo(-0.89 * world).Within(0.1);

        void Look(double x)
        {
            rig.Host.MoveCamera(static (camera, to) => camera.JumpTo(new WorldPoint(to, 0.5), 1), x);
            rig.Bridge.Settle();
        }

        (double First, double Second) At() => (rig.QuadAt(rig.Wind.Batch, 0).X, rig.QuadAt(rig.Wind.Batch, 1).X);
    }

    [Test]
    public async Task A_Barb_The_Atlas_Has_No_Room_For_Is_Left_Out_And_The_Others_Stand()
    {
        var rig = new Rig();
        rig.Show(new FlowSymbol(Lat, Lon, Ms(10), 1));
        rig.FillSpriteAtlas();

        rig.Show(new FlowSymbol(Lat, Lon, Ms(10), 1), new FlowSymbol(Lat + 0.1, Lon, Ms(20), 1));

        await Assert.That(rig.Quads(rig.Wind.Batch)).IsEqualTo(1);
        await Assert.That(rig.Shape()).IsEqualTo(SpriteShape.WindBarb0 + 2);
    }

    [Test]
    public async Task A_Change_Of_Theme_Draws_The_Barbs_In_The_New_Colours()
    {
        var rig = new Rig();
        rig.Show(new FlowSymbol(Lat, Lon, Ms(10), 1));
        var night = new Rgba(255, 154, 122, 255);

        rig.Bridge.Colors[WindBarbs.Look.InkToken] = night.Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();

        await Assert.That(rig.SpriteSpecOf(rig.Quad(rig.Wind.Batch))[3]).IsEqualTo((double)night.Packed);
        // One that comes after it too.
        rig.Show(new FlowSymbol(Lat, Lon, Ms(20), 1));
        await Assert.That(rig.SpriteSpecOf(rig.Quad(rig.Wind.Batch))[3]).IsEqualTo((double)night.Packed);
    }

    // The atlas holds the day's sprite already, so nothing but the layer itself
    // says that the barbs are to be written again.
    [Test]
    public async Task A_Theme_Seen_Before_Draws_The_Barbs_In_Its_Colours_Again()
    {
        var rig = new Rig();
        rig.Show(new FlowSymbol(Lat, Lon, Ms(10), 1));
        double day = rig.SpriteSpecOf(rig.Quad(rig.Wind.Batch))[3];
        string ink = WindBarbs.Look.InkToken;
        var dayInk = rig.Bridge.Colors.GetValueOrDefault(ink);
        rig.Bridge.Colors[ink] = new Rgba(255, 154, 122, 255).Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();

        if (dayInk == default) rig.Bridge.Colors.Remove(ink);
        else rig.Bridge.Colors[ink] = dayInk;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();

        await Assert.That(rig.SpriteSpecOf(rig.Quad(rig.Wind.Batch))[3]).IsEqualTo(day);
    }

    [Test]
    public async Task A_Barb_That_Comes_Back_After_A_Change_Of_Theme_Is_In_The_New_Colours()
    {
        var rig = new Rig();
        rig.Show(new FlowSymbol(Lat, Lon, Ms(10), 1));
        rig.Wind.Clear();
        var night = new Rgba(255, 154, 122, 255);
        rig.Bridge.Colors[WindBarbs.Look.InkToken] = night.Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();

        rig.Show(new FlowSymbol(Lat, Lon, Ms(10), 1));

        await Assert.That(rig.SpriteSpecOf(rig.Quad(rig.Wind.Batch))[3]).IsEqualTo((double)night.Packed);
    }

    [Test]
    public async Task A_Disposed_Layer_Is_Off_The_Chart()
    {
        var rig = new Rig();
        rig.Show(new FlowSymbol(Lat, Lon, Ms(10), 1));

        rig.Wind.Dispose();
        rig.Bridge.Settle();

        await Assert.That(rig.Has(rig.Wind.Batch)).IsFalse();
    }
}
