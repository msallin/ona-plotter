using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Forecast;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.Forecast;

/// <summary>
/// <see cref="CurrentLayer"/> through <see cref="FakeGlBridge"/>: what its
/// arrows look like (<see cref="CurrentArrows"/>), and the drift beside them
/// (<see cref="DriftFigures"/>), which gives way to every other label. The
/// arrows are drawn by the <see cref="FlowLayer"/> of the wind.
/// </summary>
public class CurrentLayerTests
{
    private const double Lat = 54.3, Lon = 10.1;

    private sealed class Rig : ChartRig
    {
        public override GlEngineHost Host { get; }
        public GlyphAtlas Glyphs { get; }
        public FlowLayer Wind { get; }
        public CurrentLayer Current { get; }
        /// <summary>The names of the map, above the figures.</summary>
        public FakeLabelSource Names { get; } = new();

        public Rig()
        {
            Glyphs = new GlyphAtlas(Bridge, NullLogger<Rig>.Instance);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                NullLogger<Rig>.Instance, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0, labelMetrics: Glyphs);
            Glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 12, 0);
            Glyphs.AddSource(Names);
            var names = new LowerLabels(Host, Names, Glyphs, QuadRecord.GlyphTexture, SceneSlot.MapNames);
            Host.AddStage(FramePhase.Labels, new NamesStage(names));
            Wind = new FlowLayer(Host, WindBarbs.Look, FlowLayer.WindOrder);
            Current = new CurrentLayer(Host, Glyphs, names, new BarbObstacles(Host.Camera, Wind));
            Settle();
        }

        private sealed class NamesStage(LowerLabels names) : IFrameStage
        {
            public void Run(double t) => names.Draw(t);
        }

        public void Settle()
        {
            for (int i = 0; i < 3; i++)
            {
                Host.RequestFrame();
                Bridge.Settle(1000);
            }
        }

        public void Show(params FlowSymbol[] symbols)
        {
            Current.Set(symbols);
            Settle();
        }

        public (SpriteShape Shape, float Px, float Turn) Arrow(int i = 0)
        {
            var q = Quad(Current.Arrows.Batch, i);
            var spec = SpriteSpecOf(q);
            // The sprite has room for its edge, the arrow does not grow by it.
            float full = (float)(q[QuadRecord.OffsetW] / BoxOf(spec));
            return ((SpriteShape)spec[0], full * CurrentArrows.LongestPx, q[QuadRecord.Rotation]);
        }

        private static double BoxOf(ReadOnlySpan<double> spec) => spec[1] + spec[2] + 2;

        public string[] Figures => [.. Current.Figures.Placed.ToArray().Select(p => p.Text).Order(StringComparer.Ordinal)];

        /// <summary>A label where the figure of the arrow in the middle would
        /// be.</summary>
        public static LabelCandidate Beside(LabelPriority priority) =>
            new(1, Projection.ToWorld(Lat, Lon), 20, 0, LabelAlign.Right, priority, LabelLook.Name, "Freya", 0);
    }

    private static float Ms(double knots) => (float)(knots / Unit.MsToKnots);

    private static FlowSymbol At(double knots, double lonOffset = 0, float direction = 1.25f) => new(Lat, Lon + lonOffset, Ms(knots), direction);

    [Test]
    [Arguments(0.05, SpriteShape.CurrentSlack, 34f, 0f)]
    [Arguments(0.11, SpriteShape.CurrentArrow, 16.66f, 1.25f)]
    [Arguments(1.5, SpriteShape.CurrentArrow, 25f, 1.25f)]
    [Arguments(3, SpriteShape.CurrentArrow, 34f, 1.25f)]
    [Arguments(9, SpriteShape.CurrentArrow, 34f, 1.25f)]
    public async Task An_Arrow_Points_Where_The_Water_Goes_And_Grows_With_Its_Drift(double knots, SpriteShape shape, float px, float turn)
    {
        var rig = new Rig();

        rig.Show(At(knots));

        var arrow = rig.Arrow();
        await Assert.That((arrow.Shape, arrow.Turn)).IsEqualTo((shape, turn));
        await Assert.That(arrow.Px).IsEqualTo(px).Within(0.05f);
        var q = rig.Quad(rig.Current.Arrows.Batch);
        await Assert.That((q[QuadRecord.OffsetX], q[QuadRecord.OffsetY])).IsEqualTo((-q[QuadRecord.OffsetW] / 2, -q[QuadRecord.OffsetH] / 2));
        await Assert.That(q[QuadRecord.NorthUp]).IsEqualTo(1f);
    }

    [Test]
    public async Task The_Current_Is_Under_The_Wind()
    {
        var rig = new Rig();
        // Its staff points away from the figure, which would make room for it.
        rig.Wind.Set([At(20, direction: 4)]);
        rig.Show(At(1));

        var order = rig.Bridge.DrawOrder.ToList();
        int arrows = order.IndexOf(rig.Current.Arrows.Batch.Value), figures = order.IndexOf(rig.Current.Figures.Batch.Value);
        await Assert.That(arrows).IsGreaterThanOrEqualTo(0);
        await Assert.That(figures).IsGreaterThan(arrows);
        await Assert.That(order.IndexOf(rig.Wind.Batch.Value)).IsGreaterThan(figures);
    }

    [Test]
    public async Task The_Drift_Is_Written_Beside_Each_Arrow_In_The_Helms_Unit()
    {
        var rig = new Rig();

        rig.Show(At(0.04), At(1.24, 0.02), At(2, -0.02), At(1, 0.04, float.NaN));

        // None beside water that stands, nor where there is no arrow.
        await Assert.That(rig.Figures).IsEquivalentTo(["1.2", "2.0"]);
        var figure = rig.Current.Figures.Placed.ToArray().Single(p => p.Text == "2.0");
        await Assert.That(figure.OffsetX).IsGreaterThan(rig.Arrow(2).Px / 2);
        await Assert.That(rig.Quads(rig.Current.Figures.Batch)).IsEqualTo(2);

        rig.Current.SetUnits(UnitSystem.Metric);
        rig.Settle();
        await Assert.That(rig.Figures).IsEquivalentTo(["2.3", "3.7"]);

        rig.Current.Clear();
        rig.Settle();
        await Assert.That(rig.Figures).IsEmpty();
        await Assert.That(rig.Has(rig.Current.Figures.Batch)).IsFalse();
    }

    [Test]
    public async Task Equal_Currents_Draw_Nothing_Anew()
    {
        var rig = new Rig();
        rig.Show(At(1), At(2, 0.02, float.NaN));
        long version = rig.Current.Figures.LabelVersion;

        rig.Current.Set([At(1), At(2, 0.02, float.NaN)]);
        rig.Current.SetUnits(UnitSystem.NauticalMetric);

        await Assert.That(rig.Current.Figures.LabelVersion).IsEqualTo(version);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task A_Drift_The_Arrow_Does_Not_Show_Changes_The_Figure()
    {
        var rig = new Rig();
        rig.Show(At(4));
        var arrow = rig.Arrow();

        rig.Show(At(5));

        await Assert.That(rig.Arrow()).IsEqualTo(arrow);
        await Assert.That(rig.Figures).IsEquivalentTo(["5.0"]);
    }

    [Test]
    [Arguments(LabelPriority.NamedVessel)]
    [Arguments(LabelPriority.Danger)]
    public async Task A_Figure_Gives_Way_To_A_Label(LabelPriority priority)
    {
        var rig = new Rig();
        rig.Show(At(2), At(1, 0.03));
        await Assert.That(rig.Figures).IsEquivalentTo(["1.0", "2.0"]);

        var vessels = new FakeLabelSource(Rig.Beside(priority));
        rig.Host.AddLabelSource(vessels);
        rig.Settle();

        var placed = rig.PlacedFor(vessels).Single();
        await Assert.That(placed.OffsetX).IsEqualTo(20f);
        await Assert.That(rig.Figures).IsEquivalentTo(["1.0"]);
    }

    [Test]
    public async Task A_Figure_Gives_Way_To_A_Name_Of_The_Map_And_Comes_Back_After_It()
    {
        var rig = new Rig();
        rig.Show(At(2), At(1, 0.03));

        rig.Names.Set(Rig.Beside(LabelPriority.Place));
        rig.Settle();
        await Assert.That(rig.Figures).IsEquivalentTo(["1.0"]);

        rig.Names.Set();
        rig.Settle();
        await Assert.That(rig.Figures).IsEquivalentTo(["1.0", "2.0"]);
    }

    [Test]
    public async Task A_Figure_Covers_No_Arrow()
    {
        var rig = new Rig();
        // The second arrow is where the figure of the first would be.
        double beside = 30 * 360 / (256 * Math.Pow(2, 12));

        rig.Show(At(2), At(1, beside));

        await Assert.That(rig.Figures).IsEquivalentTo(["1.0"]);
        await Assert.That(rig.Quads(rig.Current.Arrows.Batch)).IsEqualTo(2);
    }

    // Both stand on the same place, the figure to the right of it on the
    // screen: a staff that points there lies over it.
    [Test]
    [Arguments(20, 90, 0, false)]
    [Arguments(20, 270, 0, true)]
    [Arguments(20, 200, 0, true)]
    [Arguments(20, 180, 90, false)]
    [Arguments(20, 90, 90, true)]
    [Arguments(0, 90, 0, true)]
    public async Task A_Figure_Is_Not_Drawn_Under_A_Barb(double knots, double fromDeg, double bearing, bool drawn)
    {
        var rig = new Rig();
        rig.Host.Camera.JumpTo(bearingDeg: bearing);
        rig.Show(At(2), At(1, 0.03));
        await Assert.That(rig.Figures).IsEquivalentTo(["1.0", "2.0"]);

        rig.Wind.Set([At(knots, direction: (float)(fromDeg * Math.PI / 180))]);
        rig.Settle();
        await Assert.That(rig.Figures).IsEquivalentTo(drawn ? ["1.0", "2.0"] : (string[])["1.0"]);

        rig.Wind.Clear();
        rig.Settle();
        await Assert.That(rig.Figures).IsEquivalentTo(["1.0", "2.0"]);
    }

    // The feathers are on the staff's other side in the southern hemisphere:
    // seen from the figure below or above it, only one of the two is in its way.
    [Test]
    [Arguments(54.3, 40, false)]
    [Arguments(-33.9, 40, true)]
    [Arguments(54.3, 140, true)]
    [Arguments(-33.9, 140, false)]
    public async Task A_Figure_Goes_Clear_Of_The_Feathers_On_Either_Side_Of_The_Equator(double lat, double fromDeg, bool drawn)
    {
        var rig = new Rig();
        rig.Host.Camera.JumpTo(Projection.ToWorld(lat, Lon));
        rig.Show(new FlowSymbol(lat, Lon, Ms(2), 1.25f));

        float from = (float)(fromDeg * Math.PI / 180);
        // The second is well off the chart.
        rig.Wind.Set([new FlowSymbol(lat, Lon, Ms(20), from), new FlowSymbol(lat, Lon + 5, Ms(20), from)]);
        rig.Settle();

        await Assert.That(rig.Figures).IsEquivalentTo(drawn ? ["2.0"] : (string[])[]);
    }

    [Test]
    public async Task A_Disposed_Layer_Is_Off_The_Chart()
    {
        var rig = new Rig();
        rig.Show(At(1));

        rig.Current.Dispose();
        rig.Settle();

        await Assert.That(rig.Has(rig.Current.Arrows.Batch) || rig.Has(rig.Current.Figures.Batch)).IsFalse();
    }
}
