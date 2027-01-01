using OnaPlotter.Engine.Facades;
using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Tests.Engine.Vector;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapNames"/> on the engine and <see cref="FakeGlBridge"/>: which
/// names of the vector base map's tiles are on the chart, when they follow the
/// view, and that no other label is ever the worse for them.
/// </summary>
public class MapNamesTests
{
    private static readonly WorldPoint Center = Projection.ToWorld(53.87, 8.7);

    /// <summary>A named thing: a point, or with <paramref name="To"/> a line
    /// from there.</summary>
    private sealed record Named(string Layer, string Kind, string Name, WorldPoint At, int Rank = 0, WorldPoint? To = null, string Key = "class");

    private sealed class Rig
    {
        /// <param name="slow">Every look at the clock takes a millisecond, so
        /// labels are placed over many frames.</param>
        public Rig(double zoom = 13, bool vector = true, bool slow = false, IHarbourNames? others = null, Action<GlEngineHost>? before = null,
            bool decodesSlowly = false, IHarbourNames? more = null)
        {
            Bridge.TileFile = File;
            var step = TimeSpan.FromMilliseconds(slow ? 1 : 0.001);
            Labels = new GlyphAtlas(Bridge, Log);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), Log, 0, 22,
                gridPhaseMs: 0, labelMetrics: Labels, labelBudgetClock: new SteppingTimeProvider(step),
                tileBudgetClock: new SteppingTimeProvider(decodesSlowly ? TimeSpan.FromMilliseconds(20) : TimeSpan.Zero));
            Labels.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Center, zoom, 0);
            before?.Invoke(Host);
            Names = new MapNames(Host, Log, more is null ? [others ?? Others] : [others ?? Others, more]);
            Charts = new ChartLayers(Host, new MapAttribution(Bridge), Log, NoOpLayers.Silent);
            if (vector) Charts.AddChartLayer(new ChartSource("base", "https://v/{z}/{x}/{y}.pbf", 0, 14, null, 0, "", false, OsmBaseStyle.Id));
        }

        public sealed class Harbours : IHarbourNames
        {
            public bool NamesMarinas { get; set; }
            public bool NamesHarbours { get; set; }
        }

        public Harbours Others { get; } = new();
        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<MapNamesTests> Log { get; } = new();
        public GlyphAtlas Labels { get; }
        public GlEngineHost Host { get; }
        public MapNames Names { get; }
        public ChartLayers Charts { get; }

        /// <summary>What there is in the world; the tiles that come in later
        /// have it.</summary>
        public List<Named> World { get; } = [];

        /// <summary>A place <paramref name="x"/>, <paramref name="y"/> px off the
        /// middle of the view at <paramref name="zoom"/>.</summary>
        public static WorldPoint At(double x, double y, double zoom = 13) =>
            new(Center.X + x / (256 * Math.Pow(2, zoom)), Center.Y + y / (256 * Math.Pow(2, zoom)));

        public Rig With(string kind, string name, double x = 0, double y = 0, int rank = 0)
        {
            World.Add(new(kind is "bay" or "strait" or "lake" or "sea" ? "water_name" : "place", kind, name, At(x, y), rank));
            return this;
        }

        public Rig WithPoi(string kind, string name, double x = 0, double y = 0, int rank = 0)
        {
            World.Add(new("poi", kind, name, At(x, y), rank, Key: "subclass"));
            return this;
        }

        /// <param name="wide">Whether it has banks on the map.</param>
        public Rig WithRiver(string name, double x0, double y0, double x1, double y1, string kind = "river", bool wide = true)
        {
            World.Add(new("waterway", kind, name, At(x0, y0), To: At(x1, y1)));
            if (wide) World.Add(new("water", "river", name, At(x0, y0), To: At(x1, y1)));
            return this;
        }

        // The tile with a margin, as the server cuts them.
        private byte[] File((int Source, int Z, int X, int Y) t)
        {
            var tile = new MvtWriter();
            int scale = 4096 << t.Z;
            int X(WorldPoint p) => (int)Math.Round(p.X * scale - t.X * 4096.0);
            int Y(WorldPoint p) => (int)Math.Round(p.Y * scale - t.Y * 4096.0);
            foreach (var layer in World.GroupBy(w => w.Layer))
            {
                tile.Layer(layer.Key, l =>
                {
                    foreach (var w in layer)
                    {
                        (string, object)[] tags = [(w.Key, w.Kind), ("name", w.Name), ("rank", w.Rank)];
                        // An area as wide as 200 units.
                        if (w is { Layer: "water", To: { } end })
                            l.Polygon([[X(w.At) - 100, Y(w.At) - 100, X(end) + 100, Y(end) - 100, X(end) + 100, Y(end) + 100, X(w.At) - 100, Y(w.At) + 100]], tags);
                        else if (w.To is { } to) l.Line([[X(w.At), Y(w.At), X(to), Y(to)]], tags);
                        else if (X(w.At) is > -64 and < 4160 && Y(w.At) is > -64 and < 4160) l.Points([X(w.At), Y(w.At)], tags);
                    }
                });
            }
            return tile.ToArray();
        }

        public Rig Settle()
        {
            for (int i = 0; i < 3; i++)
            {
                Host.RequestFrame();
                Bridge.Settle(5000);
                Bridge.Clock += MapFrame.RingSettleMs;
            }
            return this;
        }

        public Rig Look(double x, double y, double zoom = 13)
        {
            Host.MoveCamera(static (camera, to) => camera.JumpTo(to.Item1, to.zoom, camera.BearingDeg), (At(x, y), zoom));
            return Settle();
        }

        // The middle of a tile of zoom 13, and of one of the cells that tell
        // places apart: what is so many px off it is so exactly.
        private static readonly WorldPoint Grid = new(4096.5 / 8192, 2560.5 / 8192);

        public static WorldPoint OffGrid(double x, double y, double zoom = 13) =>
            new(Grid.X + x / (256 * Math.Pow(2, zoom)), Grid.Y + y / (256 * Math.Pow(2, zoom)));

        public Rig OverGrid(double zoom = 13)
        {
            Host.MoveCamera(static (camera, to) => camera.JumpTo(Grid, to, 0), zoom);
            return Settle();
        }

        public Rig Town(string name, double x, double y = 0, double zoom = 13)
        {
            World.Add(new("place", "town", name, OffGrid(x, y, zoom)));
            return this;
        }

        public Rig River(string name, double x0, double y0, double x1, double y1)
        {
            World.Add(new("waterway", "river", name, OffGrid(x0, y0), To: OffGrid(x1, y1)));
            World.Add(new("water", "river", name, OffGrid(x0, y0), To: OffGrid(x1, y1)));
            return this;
        }

        /// <summary>The names there are for the view, most important
        /// first.</summary>
        public List<string> Offered => [.. Names.Offered.ToArray().Select(c => c.Text)];

        /// <summary>The names drawn, by what the renderer has.</summary>
        public List<string> Drawn
        {
            get
            {
                if (!Bridge.Batches.TryGetValue(Names.Batch.Value, out var batch)) return [];
                var names = new List<string>();
                for (int i = 0; i < batch.Records.Length; i += QuadRecord.Floats)
                {
                    var r = batch.Records.AsSpan(i, QuadRecord.Floats);
                    if (MemoryMarshal.Cast<float, int>(r)[QuadRecord.Texture] != QuadRecord.MapNameTexture) throw new InvalidOperationException("another texture");
                    float x = r[QuadRecord.U0] * Bridge.MapNameTexture.Width, y = r[QuadRecord.V0] * Bridge.MapNameTexture.Height;
                    names.Add(Bridge.MapNameSlots.Single(s => Math.Abs(s.X - x) < 0.5 && Math.Abs(s.Y - y) < 0.5).Text);
                }
                return names;
            }
        }

        public List<(ScreenPoint Min, ScreenPoint Max)> Boxes(ReadOnlySpan<PlacedLabel> labels)
        {
            var boxes = new List<(ScreenPoint, ScreenPoint)>();
            foreach (var l in labels)
            {
                var at = Host.Camera.WorldToScreen(l.Anchor) + new ScreenPoint(l.OffsetX, l.OffsetY);
                boxes.Add((at, at + new ScreenPoint(l.Width, l.Height)));
            }
            return boxes;
        }
    }

    // --- Which names ---------------------------------------------------------------------------

    [Test]
    [Arguments("place", "city", 5, 0)]
    [Arguments("place", "city", 20, 8)]
    [Arguments("place", "island", 0, 8)]
    [Arguments("place", "town", 0, 9)]
    [Arguments("water_name", "bay", 0, 0)]
    [Arguments("water_name", "strait", 0, 10)]
    [Arguments("place", "village", 0, 11)]
    [Arguments("place", "suburb", 0, 13)]
    [Arguments("place", "hamlet", 0, 14)]
    [Arguments("water_name", "lake", 0, 14)]
    [Arguments("poi", "marina", 0, 15)]
    [Arguments("poi", "dock", 0, 15)]
    [Arguments("poi", "ferry_terminal", 0, 16)]
    public async Task A_Name_Is_Shown_From_The_Zoom_Of_Its_Class(string layer, string kind, int rank, int from)
    {
        var rig = new Rig(Math.Max(from, 2));
        rig.World.Add(new(layer, kind, "Name", Center, rank, Key: layer == "poi" ? "subclass" : "class"));
        rig.Settle();
        string shown = kind == "marina" ? "\u2693\uFE0E Name" : "Name";
        await Assert.That(rig.Drawn).IsEquivalentTo([shown]);
        if (from == 0) return;
        // The tiles are for the nearest whole zoom, and so are the names.
        rig.Look(0, 0, from - 0.5);
        await Assert.That(rig.Drawn).IsEquivalentTo([shown]);
        rig.Look(0, 0, from - 0.6);
        await Assert.That(rig.Drawn).IsEmpty();
        await Assert.That(rig.Offered).IsEmpty();
    }

    [Test]
    public async Task The_More_Important_Name_Has_The_Room()
    {
        var rig = new Rig(16);
        foreach (var (kind, name) in new[] { ("neighbourhood", "Quarter"), ("lake", "Basin"), ("village", "Village"), ("strait", "Sound"), ("bay", "Bay"), ("town", "Town"), ("island", "Island") })
            rig.With(kind, name);
        rig.WithPoi("dock", "Dock").WithPoi("ferry_terminal", "Ferry").WithPoi("marina", "Second", rank: 9).WithPoi("marina", "Marina", rank: 2)
            .With("city", "Small city", rank: 20).With("city", "City", rank: 3).Settle();

        const string marina = "\u2693\uFE0E Marina";
        await Assert.That(rig.Offered).IsEquivalentTo([marina, "\u2693\uFE0E Second", "City", "Small city", "Island", "Town", "Bay", "Sound", "Dock", "Village", "Quarter", "Ferry", "Basin"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Drawn).IsEquivalentTo([marina]);
    }

    [Test]
    public async Task A_New_Town_Takes_The_Place_Of_A_Village_That_Was_There()
    {
        var rig = new Rig().With("village", "Village").Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Village"]);
        rig.With("town", "Town", 10);
        rig.Look(0, 0, 14);
        await Assert.That(rig.Drawn).IsEquivalentTo(["Town"]);
    }

    [Test]
    public async Task The_Sounds_Of_An_Archipelago_Leave_Room_For_Its_Villages()
    {
        var rig = new Rig();
        var rng = new Random(1);
        foreach (var (kind, count) in new[] { ("strait", 124), ("island", 41), ("village", 90) })
            for (int i = 0; i < count; i++) rig.With(kind, $"{kind} {i}", rng.Next(-500, 500), rng.Next(-370, 370));
        rig.Settle();
        int Of(string kind) => rig.Offered.Count(n => n.StartsWith(kind, StringComparison.Ordinal));
        await Assert.That((Of("island"), Of("strait"), Of("village"))).IsEqualTo((41, 100, 59));
        await Assert.That(rig.Offered.Count).IsEqualTo(MapNameList.MaxNames);
    }

    // Every tile has a city, after more villages than all of a real view.
    [Test]
    [Arguments(1, 6)]
    [Arguments(999, 4)]
    public async Task Names_Are_Chosen_From_The_First_4_000_Of_The_Tiles(int villages, int cities)
    {
        var rig = new Rig(12.5);
        // Of zoom 12: in each, the place nearest the middle of the view.
        const double Size = 1.0 / (1 << 12);
        double west = Math.Floor(Center.X / Size) - 1, north = Math.Floor(Center.Y / Size - 0.5);
        for (int i = 0; i < 6; i++)
        {
            double x = west + i % 3, y = north + i / 3;
            var place = new WorldPoint(Math.Clamp(Center.X, (x + 0.1) * Size, (x + 0.9) * Size), Math.Clamp(Center.Y, (y + 0.1) * Size, (y + 0.9) * Size));
            for (int v = 0; v < villages; v++) rig.World.Add(new("place", "village", $"Village {i} {v}", place));
            rig.World.Add(new("place", "city", $"City {i}", place));
        }
        rig.Settle();

        await Assert.That(rig.Offered.Count(n => n.StartsWith("City", StringComparison.Ordinal))).IsEqualTo(cities);
    }

    [Test]
    public async Task What_Is_Said_Already_Nearby_Is_Not_Said_Again()
    {
        var rig = new Rig(16)
            .With("town", "Cuxhaven", 5, 5).WithPoi("ferry_terminal", "Cuxhaven", 30, 30).WithPoi("ferry_terminal", "Cuxhaven", -30, 30)
            .With("lake", "Priel", 20, 10).WithRiver("Priel", 0, 0, 20, 0, "canal").Settle();
        await Assert.That(rig.Offered).IsEquivalentTo(["Cuxhaven", "Priel"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Names.Offered.ToArray().Select(c => c.Priority)).IsEquivalentTo([LabelPriority.PlaceMajor, LabelPriority.Place]);

        // Two far apart are two places.
        var two = new Rig().With("town", "Neustadt", -500).With("town", "Neustadt", 500).Settle();
        await Assert.That(two.Drawn.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Only_Names_Near_The_View_Are_Offered()
    {
        // On one tile, of which the view has a strip. Half the diagonal is
        // 640 px, and a quarter more.
        var rig = new Rig().With("town", "In the margin", 700).With("town", "Beyond it", 950).Look(100, 0);
        await Assert.That(rig.Offered).IsEquivalentTo(["In the margin"]);
        await Assert.That(rig.Drawn).IsEmpty();
        rig.Look(200, 0);
        await Assert.That(rig.Offered).IsEquivalentTo(["In the margin", "Beyond it"]);
    }

    // The names reach 800 px from the middle of this view.
    [Test]
    public async Task A_Name_At_The_Very_Reach_Is_Offered()
    {
        var rig = new Rig().Town("At it", 800).Town("Beyond it", -801).OverGrid();
        await Assert.That(rig.Offered).IsEquivalentTo(["At it"]);
    }

    // The view is 768 px high: two of one name that far apart are two places.
    [Test]
    [Arguments(768, 2)]
    [Arguments(767, 1)]
    public async Task One_Name_Is_Two_Places_From_The_Height_Of_The_View(int apart, int count)
    {
        var rig = new Rig().Town("Neustadt", -384).Town("Neustadt", apart - 384).OverGrid();
        await Assert.That(rig.Offered.Count).IsEqualTo(count);
    }

    // Close up, two kilometres are wider than the view.
    [Test]
    public async Task One_Name_Within_Two_Kilometres_Is_One_Place_However_Far_Apart_On_Screen()
    {
        var rig = new Rig().Town("Anleger", 0, zoom: 17).Town("Anleger", 800, zoom: 17).OverGrid(17);
        await Assert.That(rig.Offered).IsEquivalentTo(["Anleger"]);
    }

    [Test]
    public async Task What_Was_Said_In_The_View_Before_Does_Not_Count()
    {
        var rig = new Rig().With("town", "A", -300, rank: 1).With("town", "B", 300, rank: 2).With("town", "Neustadt", rank: 3).Settle();
        await Assert.That(rig.Offered.Count).IsEqualTo(3);
        rig.With("town", "Neustadt", 7500, rank: 1).With("town", "C", 8000, rank: 2).With("town", "Neustadt", 8500, rank: 3).Look(8000, 0);
        await Assert.That(rig.Offered).IsEquivalentTo(["Neustadt", "C", "Neustadt"]);
    }

    [Test]
    public async Task Panning_Does_Not_Change_Which_Place_Goes_First()
    {
        var rig = new Rig().With("village", "Osterby", -200).With("village", "Westerby", 200).Look(-300, 0);
        string[] before = [.. rig.Offered];
        rig.Look(300, 0);
        await Assert.That(rig.Offered).IsEquivalentTo(before, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // --- Rivers and bays -----------------------------------------------------------------------

    [Test]
    public async Task A_River_Through_Many_Tiles_Has_Its_Name_Once_Nearest_The_Middle_Where_No_Town_Is_In_The_Way()
    {
        var rig = new Rig().WithRiver("Elbe", -3000, 10, 3000, 10).Settle();
        var layer = rig.Host.Tiles.Layers[0];
        await Assert.That(layer.Tiles.Selection.Draw.ToArray().Count(t => rig.Host.VectorTiles.FeaturesOf(new TileKey(layer.Source, t.Id)).Names.Length == 1)).IsGreaterThan(1);
        await Assert.That(rig.Drawn).IsEquivalentTo(["Elbe"]);
        double Middle(Rig r) => r.Boxes(r.Names.Placed).Select((b, i) => (b, i)).Where(x => r.Names.Placed[x.i].Text == "Elbe").Select(x => (x.b.Min.X + x.b.Max.X) / 2).Single();
        double first = Middle(rig);
        await Assert.That(Math.Abs(first - 512)).IsLessThanOrEqualTo(257);

        var town = new Rig().WithRiver("Elbe", -3000, 10, 3000, 10);
        town.World.Add(new("place", "town", "Stadt", town.Host.Camera.ScreenToWorld(new ScreenPoint(first, 384 + 10))));
        town.Settle();
        await Assert.That(town.Drawn).IsEquivalentTo(["Elbe", "Stadt"]);
        await Assert.That(Math.Abs(Middle(town) - first)).IsGreaterThan(400);
    }

    [Test]
    public async Task Brooks_Have_Names_Close_Up_And_Go_After_The_River()
    {
        var rig = new Rig().WithRiver("Elbe", -3000, 0, 3000, 0);
        // Each longer within its tile than the river.
        for (int i = 0; i < 20; i++) rig.WithRiver("Brook " + i, -500 + 40 * i, 40, -500 + 40 * i + 250, 370, wide: false);
        rig.Settle();
        await Assert.That(rig.Offered).IsEquivalentTo(["Elbe"]);
        rig.Look(0, 0, 14);
        await Assert.That(rig.Offered.Count).IsEqualTo(1 + OsmBaseNames.Of(NameClass.Brook).Most);
        await Assert.That(rig.Offered[0]).IsEqualTo("Elbe");
    }

    [Test]
    public async Task A_Water_Shorter_Than_Its_Name_Goes_Without()
    {
        var rig = new Rig();
        rig.World.Add(new("water_name", "bay", "A small bay", Rig.At(0, 0), To: Rig.At(40, 0)));
        rig.World.Add(new("water_name", "bay", "A large bay", Rig.At(0, 100), To: Rig.At(80, 100)));
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["A large bay"]);
        rig.Look(0, 0, 14);
        await Assert.That(rig.Drawn).IsEquivalentTo(["A large bay", "A small bay"]);
    }

    [Test]
    public async Task The_River_With_The_Most_Of_Its_Course_In_View_Goes_First()
    {
        var rig = new Rig().WithRiver("Aller", -3000, 200, 3000, 200).WithRiver("Weser", -100, -10, 100, -10).Settle();
        await Assert.That(rig.Offered).IsEquivalentTo(["Aller", "Weser"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // Elsewhere it is the other way round, whatever was seen before.
        rig.WithRiver("Aller", 7900, -10, 8100, -10).WithRiver("Weser", 6000, 200, 10_000, 200).Look(8000, 0);
        await Assert.That(rig.Offered).IsEquivalentTo(["Weser", "Aller"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // Each river is a short piece with its middle where it is named: on the four
    // edges of the view, and just beyond them.
    [Test]
    public async Task A_River_Is_Named_Only_Where_It_Is_In_View()
    {
        var rig = new Rig()
            .River("North", -40, -384, 40, -384).River("South", -40, 384, 40, 384)
            .River("West", -512, -40, -512, 40).River("East", 512, -40, 512, 40)
            .River("Far north", 100, -394, 180, -394).River("Far south", 100, 394, 180, 394)
            .River("Far west", -522, 60, -522, 100).River("Far east", 522, 60, 522, 100)
            .OverGrid();
        await Assert.That(rig.Offered).IsEquivalentTo(["North", "South", "West", "East"]);
    }

    // Two names of five letters have room 30 px side by side, or a line of 18 px
    // above each other.
    [Test]
    [Arguments(30, 0, true)]
    [Arguments(29, 0, false)]
    [Arguments(-30, 0, true)]
    [Arguments(0, 18, true)]
    [Arguments(0, 17, false)]
    public async Task A_River_Keeps_Clear_Of_The_Names_Taken(int x, int y, bool named)
    {
        var rig = new Rig().Town("Stadt", 0).River("Fluss", x, y - 20, x, y + 20).OverGrid();
        await Assert.That(rig.Offered).IsEquivalentTo(named ? ["Stadt", "Fluss"] : new[] { "Stadt" });
    }

    [Test]
    [Arguments(24, true)]
    [Arguments(23, false)]
    public async Task A_Water_As_Long_As_Its_Name_Has_It(int length, bool named)
    {
        var rig = new Rig();
        rig.World.Add(new("water_name", "bay", "Cove", Rig.OffGrid(0, 0), To: Rig.OffGrid(length, 0)));
        await Assert.That(rig.OverGrid().Offered.Count).IsEqualTo(named ? 1 : 0);
    }

    // --- Under a chart -------------------------------------------------------------------------

    [Test]
    public async Task Names_Go_Where_A_Chart_Above_Draws_A_Tile_And_Come_Back_With_It_Gone()
    {
        var rig = new Rig().With("town", "West", -300).With("town", "East", 300).Settle();
        rig.Charts.AddChartLayer(new ChartSource("sea", "sea/{z}/{x}/{y}", 1, 18, null, 0, "", false));
        rig.Charts.SetChartLayerOrder(["base", "sea"]);
        rig.Bridge.Frame();
        // One tile of a chart of the whole world: the one the town in the east
        // is on.
        var east = Rig.At(300, 0);
        int one = rig.Bridge.Pending.Single(p => p.Value is { Z: 13 } t && t.X == (int)(east.X * 8192) && t.Y == (int)(east.Y * 8192)).Key;
        rig.Bridge.Load(one);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame(250);
        await Assert.That(rig.Drawn).IsEquivalentTo(["West"]);

        rig.Settle();
        await Assert.That(rig.Drawn).IsEmpty();
        // Under the map the chart is no cover.
        rig.Charts.SetChartLayerOrder(["sea", "base"]);
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["West", "East"]);
        rig.Charts.SetChartLayerOrder(["base", "sea"]);
        rig.Settle();
        rig.Charts.RemoveChartLayer("sea");
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["West", "East"]);
    }

    // The electronic chart has the east only: a name on it could lie on a wreck.
    [Test]
    public async Task Names_Go_Where_An_Electronic_Chart_Draws_A_Tile()
    {
        var rig = new Rig().With("town", "Westhaven", -300).With("town", "Easthaven", 300);
        var (_, lon) = Projection.ToLatLon(Center);
        var names = rig.Bridge.TileFile;
        rig.Bridge.TileFile = tile => !rig.Bridge.Sources[tile.Source].Contains("enc") ? names(tile)
            : new MvtWriter().Layer("LNDARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)])).ToArray();
        rig.Charts.AddChartLayer(new ChartSource("enc", "https://enc/{z}/{x}/{y}", 9, 16, [lon + 0.02, 53, lon + 1, 55], 0, "", false, S57Style.Id));
        rig.Charts.SetChartLayerOrder(["base", "enc"]);
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Westhaven"]);

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Westhaven", "Easthaven"]);
    }

    [Test]
    public async Task Seamarks_And_Rain_Over_The_Map_Are_No_Chart()
    {
        var rig = new Rig().With("town", "Town").Settle();
        rig.Charts.AddChartLayer(new ChartSource("seamarks", "s/{z}/{x}/{y}", 1, 18, null, 0, "", true));
        rig.Host.Tiles.Add("rain/{z}/{x}/{y}", 0, 12, 0, null, SceneSlot.RainRadar, 0, 0.5);
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Town"]);
    }

    // --- When ----------------------------------------------------------------------------------

    [Test]
    public async Task During_A_Gesture_The_Names_Ride_Along_And_Are_Read_Again_At_Its_End()
    {
        var rig = new Rig().With("town", "Here").With("town", "There", 0, -810).Settle();
        await Assert.That(rig.Offered).IsEquivalentTo(["Here"]);

        rig.Bridge.Pointer(PointerEventType.Down, 1, 500, 300);
        for (int i = 1; i <= 30; i++)
        {
            rig.Bridge.Pointer(PointerEventType.Move, 1, 500, 300 + 11 * i);
            rig.Bridge.Frame();
            // The new tiles come in meanwhile.
            rig.Bridge.LoadAll();
        }
        rig.Bridge.Frame();
        await Assert.That(rig.Offered).IsEquivalentTo(["Here"]);
        await Assert.That(rig.Drawn).IsEquivalentTo(["Here"]);

        // Held still, then let go: the first frame at rest, whether or not
        // anything else happens.
        rig.Bridge.Clock += 1000;
        rig.Bridge.Pointer(PointerEventType.Move, 1, 500, 630);
        rig.Bridge.Pointer(PointerEventType.Up, 1, 500, 630);
        rig.Bridge.Settle(5000);
        await Assert.That(rig.Offered).Contains("There");
    }

    [Test]
    public async Task During_An_Animated_Move_They_Wait_Too()
    {
        var rig = new Rig().With("town", "Town").With("suburb", "Suburb", 0, 200).Settle();
        bool moving = true;
        rig.Host.IsCameraAnimated = () => moving;
        rig.Host.MoveCamera(static (camera, z) => camera.SetZoom(z), 11);
        for (int i = 0; i < 20; i++) { rig.Bridge.StrayFrame(); rig.Bridge.LoadAll(); }
        await Assert.That(rig.Offered).IsEquivalentTo(["Town", "Suburb"]);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        moving = false;
        rig.Bridge.Settle(5000);
        await Assert.That(rig.Offered).IsEquivalentTo(["Town"]);
    }

    // The names reach past the view, so that a short pan needs no new list.
    [Test]
    public async Task A_Short_Pan_Reads_No_New_List()
    {
        // On a view 1024 by 768 px they reach 800 px from its middle, and a new
        // list is due after a pan of 80.
        var rig = new Rig().With("town", "Far", 0, -780).With("town", "Here").Settle();
        await Assert.That(rig.Offered).IsEquivalentTo(["Far", "Here"]);

        rig.Look(0, 40);
        await Assert.That(rig.Offered).IsEquivalentTo(["Far", "Here"]);
        rig.Look(0, 90);
        await Assert.That(rig.Offered).IsEquivalentTo(["Here"]);
    }

    [Test]
    public async Task A_New_List_Follows_The_Last_No_Sooner_Than_Its_Interval()
    {
        var rig = new Rig(15).WithPoi("marina", "Marina").Settle();
        bool Offered() => rig.Offered.Count > 0;
        void Frame(double stepMs, bool others)
        {
            rig.Others.NamesMarinas = others;
            rig.Bridge.StrayFrame(stepMs);
        }

        Frame(10_000, others: true);
        await Assert.That(Offered()).IsFalse();
        Frame(MapNames.ListIntervalMs - 1, others: false);
        await Assert.That(Offered()).IsFalse();
        Frame(1, others: false);
        await Assert.That(Offered()).IsTrue();
    }

    [Test]
    public async Task The_Wait_For_Tiles_Ends_When_It_Is_Due()
    {
        var rig = new Rig(decodesSlowly: true);
        for (int i = 0; i < 40; i++) rig.With("village", "Village " + i, -480 + i % 5 * 220, -360 + i / 5 * 90);
        rig.Bridge.Frame();
        rig.Bridge.LoadAll();
        var wake = (IWakeSource)rig.Names;
        for (int i = 0; wake.NextWakeMs != rig.Bridge.Clock + MapNames.LongestWaitMs; i++)
        {
            if (i > 20) throw new InvalidOperationException("the names never waited");
            rig.Bridge.Frame();
        }
        await Assert.That(rig.Offered).IsEmpty();

        rig.Bridge.StrayFrame(MapNames.LongestWaitMs);

        await Assert.That(rig.Host.VectorTiles.IsDecodingView).IsTrue();
        await Assert.That(rig.Offered).IsNotEmpty();
    }

    [Test]
    public async Task At_Rest_Nothing_Is_Sent_And_No_Frame_Asked_For()
    {
        var rig = new Rig().With("town", "Town").Settle();
        var source = new FakeLabelSource();
        rig.Host.AddLabelSource(source);
        rig.Settle();
        long version = ((ILabelSource)source).LabelVersion;
        rig.Bridge.ClearLog();
        for (int i = 0; i < 5; i++) rig.Bridge.StrayFrame(300);
        await Assert.That(rig.Bridge.Log).IsEmpty();
        await Assert.That(source.LabelVersion).IsEqualTo(version);

        // A small pan moves the camera alone.
        rig.Host.MoveCamera(static (camera, _) => camera.PanByScreen(10, 5), 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Log.Any(l => l.StartsWith("upload", StringComparison.Ordinal) || l.Contains("Names", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Tiles_In_View_That_Are_Being_Decoded_Are_Waited_For_But_Not_For_Long()
    {
        // The decoder takes a tile in every frame.
        var rig = new Rig(decodesSlowly: true);
        for (int i = 0; i < 40; i++) rig.With("village", "Village " + i, -480 + i % 5 * 220, -360 + i / 5 * 90);
        rig.Bridge.Frame();
        double from = rig.Bridge.Clock;
        rig.Bridge.LoadAll();
        var counts = new List<int>();
        while (rig.Host.VectorTiles.IsDecodingView)
        {
            rig.Bridge.Frame();
            if (counts.LastOrDefault() != rig.Offered.Count) counts.Add(rig.Offered.Count);
        }
        rig.Bridge.Settle(5000);
        await Assert.That(counts).IsEmpty();
        await Assert.That(rig.Offered.Count).IsEqualTo(40);
        await Assert.That(rig.Bridge.Clock - from).IsLessThan(MapNames.LongestWaitMs);

        // On a machine that takes long over them they come before the last tile.
        var slow = new Rig(decodesSlowly: true);
        slow.World.AddRange(rig.World);
        slow.Bridge.Frame();
        slow.Bridge.LoadAll();
        double start = slow.Bridge.Clock;
        while (slow.Offered.Count == 0) slow.Bridge.Frame(700);
        await Assert.That(slow.Host.VectorTiles.IsDecodingView).IsTrue();
        await Assert.That(slow.Bridge.Clock - start).IsBetween(MapNames.LongestWaitMs, MapNames.LongestWaitMs + 1500);
    }

    [Test]
    public async Task A_View_Full_Of_New_Names_Draws_Them_Over_Several_Frames()
    {
        var rig = new Rig().With("town", "First").Settle();
        for (int i = 0; i < 150; i++) rig.With(i % 2 == 0 ? "village" : "strait", "Name " + i, -480 + i % 10 * 100, -350 + i / 10 * 40);
        rig.Bridge.MapNameDraws.Clear();
        rig.Look(0, 0, 14);
        await Assert.That(rig.Bridge.MapNameDraws.Max()).IsLessThanOrEqualTo(MapNames.NewPerFrame);
        await Assert.That(rig.Drawn.Count).IsGreaterThan(20);
        await Assert.That(rig.Names.Glyphs.LeftOutCount).IsEqualTo(0);
    }

    [Test]
    public async Task On_A_Turned_Chart_The_Names_Stay_Upright_And_Apart()
    {
        var rig = new Rig().With("town", "One", 0, 0).With("town", "Two", 100, 0).With("town", "Three", 0, 100).Settle();
        await Assert.That(rig.Drawn.Count).IsEqualTo(3);
        rig.Host.MoveCamera(static (camera, _) => camera.SetBearing(90), 0);
        rig.Settle();
        await Assert.That(rig.Drawn.Count).IsEqualTo(3);
        float[] records = rig.Bridge.Batches[rig.Names.Batch.Value].Records;
        for (int i = 0; i < records.Length; i += QuadRecord.Floats)
            await Assert.That((records[i + QuadRecord.Rotation], records[i + QuadRecord.NorthUp])).IsEqualTo((0f, 0f));
        // East is up: what lay to the right is above.
        var boxes = rig.Boxes(rig.Names.Placed);
        string[] names = [.. rig.Names.Placed.ToArray().Select(p => p.Text)];
        await Assert.That(boxes[Array.IndexOf(names, "Two")].Max.Y).IsLessThan(boxes[Array.IndexOf(names, "One")].Min.Y);
    }

    [Test]
    public async Task Over_The_Antimeridian_Names_Are_On_Both_Sides()
    {
        var rig = new Rig(zoom: 9);
        var line = new WorldPoint(1, Projection.ToWorld(-16.5, 180).Y);
        double px = 1 / (256 * Math.Pow(2, 9));
        rig.World.Add(new("place", "town", "West", new WorldPoint(1 - 200 * px, line.Y)));
        rig.World.Add(new("place", "town", "East", new WorldPoint(200 * px, line.Y)));
        rig.Host.MoveCamera(static (camera, to) => camera.JumpTo(to), line);
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["West", "East"]);
        var boxes = rig.Boxes(rig.Names.Placed);
        await Assert.That(boxes.All(b => b.Min.X > 0 && b.Max.X < 1024)).IsTrue();
    }

    // --- With and without it ------------------------------------------------------------------------------

    [Test]
    public async Task Harbours_Another_Layer_Names_Are_Left_To_It()
    {
        var rig = new Rig(16).With("town", "Town").WithPoi("marina", "Marina", 0, 10).WithPoi("harbour", "Harbour", 0, 20).WithPoi("dock", "Dock", 0, 30)
            .WithPoi("ferry_terminal", "Ferry", 0, 40).Settle();
        await Assert.That(rig.Drawn.Count).IsEqualTo(5);
        rig.Others.NamesMarinas = true;
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Town", "\u2693\uFE0E Harbour", "Dock", "Ferry"]);
        (rig.Others.NamesMarinas, rig.Others.NamesHarbours) = (false, true);
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Town", "\u2693\uFE0E Marina", "Dock", "Ferry"]);
        rig.Others.NamesHarbours = false;
        int draws = rig.Bridge.MapNameDraws.Count;
        rig.Settle();
        await Assert.That(rig.Drawn.Count).IsEqualTo(5);
        await Assert.That(rig.Bridge.MapNameDraws.Count).IsEqualTo(draws);
    }

    [Test]
    public async Task What_Any_Of_Two_Layers_Names_Is_Left_To_It()
    {
        var other = new Rig.Harbours { NamesMarinas = true };
        var rig = new Rig(16, more: other).WithPoi("marina", "Marina", 0, 10).WithPoi("harbour", "Harbour", 0, 20).Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["\u2693\uFE0E Harbour"]);
        rig.Others.NamesHarbours = true;
        rig.Settle();
        await Assert.That(rig.Drawn).IsEmpty();
    }

    [Test]
    public async Task Without_The_Vector_Map_There_Is_Nothing()
    {
        var rig = new Rig(vector: false);
        rig.Charts.AddChartLayer(new ChartSource("osm", "osm/{z}/{x}/{y}", 1, 18, null, 0, "", false));
        rig.Settle();
        await Assert.That(rig.Bridge.MapNameDraws).IsEmpty();
        await Assert.That(rig.Bridge.Batches.Values.Any(b => b.Slot == SceneSlot.MapNames)).IsFalse();

        var map = new Rig().With("town", "Town").Settle();
        map.Charts.RemoveChartLayer("base");
        map.Settle();
        await Assert.That(map.Drawn).IsEmpty();
        await Assert.That(map.Offered).IsEmpty();
    }

    [Test]
    public async Task A_Lost_Context_And_Another_Theme_Draw_The_Same_Names_Again()
    {
        var rig = new Rig().With("town", "Town").With("bay", "Bay", 0, 100).Settle();
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Town", "Bay"]);
        await Assert.That(rig.Bridge.Pending).IsEmpty();

        rig.Names.Glyphs.SetLooks(LabelLooks.LightBigType);
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Town", "Bay"]);
        await Assert.That(rig.Names.Placed[0].Height).IsGreaterThan(17);
    }

    [Test]
    public async Task Disposed_It_Leaves_Nothing_Behind()
    {
        var rig = new Rig().With("town", "Town").Settle();
        rig.Names.Dispose();
        rig.Names.Dispose();
        rig.Settle();
        await Assert.That(rig.Bridge.Batches.Values.Any(b => b.Slot == SceneSlot.MapNames)).IsFalse();
    }

    // --- When it fails -------------------------------------------------------------------------

    private static async Task CheckNamesAreOffAndTheChartIsNot(Rig rig, FakeLabelSource vessels)
    {
        // The names alone are gone, for good, and it is said once.
        for (int i = 0; i < 10; i++)
        {
            vessels.Set(Vessel(1, Rig.At(100 + i, 100), text: "Freya " + i));
            rig.Host.MoveCamera(static (camera, n) => camera.PanByScreen(n % 2 == 0 ? 40 : -40, 0), i);
            rig.Bridge.Frame(250);
            rig.Bridge.LoadAll();
            await Assert.That(rig.Host.Labels!.Placed.ToArray().Select(p => p.Text)).IsEquivalentTo(["Freya " + i]);
        }
        await Assert.That(rig.Drawn).IsEmpty();
        await Assert.That(rig.Offered).IsEmpty();
        await Assert.That(rig.Host.Health.HasFailed).IsFalse();
        await Assert.That(rig.Bridge.Batches.Values.Count(b => b.Slot == SceneSlot.BaseCharts)).IsGreaterThan(0);
        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("names of the map failed", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Renderer_That_Cannot_Draw_Names_Costs_The_Names_Alone(bool measuring)
    {
        var rig = new Rig().With("town", "Town").Settle();
        var vessels = new FakeLabelSource(Vessel(1, Rig.At(100, 100)));
        rig.Host.AddLabelSource(vessels);
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Town"]);

        if (measuring) rig.Bridge.ThrowOnMeasureMapNames = true;
        else rig.Bridge.ThrowOnDrawMapNames = true;
        rig.With("village", "Village", 0, 100).Look(0, 0, 14);
        await Assert.That(rig.Drawn).IsEmpty();
        await CheckNamesAreOffAndTheChartIsNot(rig, vessels);

        // It works again, and they stay off until the map is switched on anew.
        rig.Bridge.ThrowOnMeasureMapNames = rig.Bridge.ThrowOnDrawMapNames = false;
        rig.Look(0, 0, 14);
        await Assert.That(rig.Drawn).IsEmpty();
        rig.Charts.RemoveChartLayer("base");
        rig.Settle();
        rig.Charts.AddChartLayer(new ChartSource("base", "https://v/{z}/{x}/{y}.pbf", 0, 14, null, 0, "", false, OsmBaseStyle.Id));
        rig.Settle();
        await Assert.That(rig.Drawn).IsEquivalentTo(["Town", "Village"]);
    }

    /// <summary>Throws for whoever reads it after the placer.</summary>
    private sealed class FaultySource : ILabelSource
    {
        public bool Faulty { get; set; }
        public long LabelVersion => 1;
        public ReadOnlySpan<LabelCandidate> LabelCandidates => Faulty ? throw new InvalidOperationException("a faulty source") : [];
        public int DangerCount => 0;
    }

    [Test]
    public async Task A_Source_Or_A_Layer_That_Fails_While_The_Names_Are_Made_Costs_The_Names_Alone()
    {
        foreach (bool atList in new[] { true, false })
        {
            var source = new FaultySource();
            bool on = false;
            var others = new FaultyHarbours();
            // Before the names' own stage, and after it.
            var rig = new Rig(others: others, before: host => host.AddStage(FramePhase.Labels, new ActionStage(_ => source.Faulty = on)));
            rig.Host.AddStage(FramePhase.Labels, new ActionStage(_ => source.Faulty = false));
            rig.With("town", "Town");
            var vessels = new FakeLabelSource(Vessel(1, Rig.At(100, 100)));
            rig.Host.AddLabelSource(vessels);
            rig.Host.AddLabelSource(source);
            rig.Settle();
            await Assert.That(rig.Drawn).IsEquivalentTo(["Town"]);
            if (atList) others.Faulty = true;
            else on = true;
            rig.Look(50, 0);
            await CheckNamesAreOffAndTheChartIsNot(rig, vessels);
        }
    }

    private sealed class FaultyHarbours : IHarbourNames
    {
        public bool Faulty { get; set; }
        public bool NamesMarinas => Faulty ? throw new InvalidOperationException("a faulty layer") : false;
        public bool NamesHarbours => false;
    }

    // --- Beside the labels the helm steers by --------------------------------------------------

    private static LabelCandidate Vessel(int key, WorldPoint at, LabelPriority priority = LabelPriority.NamedVessel, string? text = null) => new(key, at, 14, 0,
        LabelAlign.Right, priority, priority >= LabelPriority.Danger ? LabelLook.CpaDanger : LabelLook.Name, text ?? "Vessel " + key, 24);

    private static Rig Crowded(bool slow = false)
    {
        var rig = new Rig(slow: slow);
        for (int i = 0; i < 180; i++) rig.With(i % 3 == 0 ? "town" : "village", "Place " + i, -500 + i % 12 * 85, -370 + i / 12 * 50);
        return rig;
    }

    [Test]
    public async Task Names_Keep_Off_Every_Label_And_Its_Symbol()
    {
        var rig = Crowded().Settle();
        int alone = rig.Drawn.Count;
        var rng = new Random(4);
        var vessels = new FakeLabelSource([.. Enumerable.Range(1, 60).Select(i => Vessel(i, Rig.At(rng.Next(-500, 500), rng.Next(-370, 370)),
            i switch { 1 => LabelPriority.Distress, < 4 => LabelPriority.Danger, 4 => LabelPriority.OwnShip, < 20 => LabelPriority.Aton, _ => LabelPriority.NamedVessel }))]);
        rig.Host.AddLabelSource(vessels);
        rig.Settle();

        await Assert.That(rig.Drawn.Count).IsLessThan(alone).And.IsGreaterThan(20);
        var names = rig.Boxes(rig.Names.Placed);
        var taken = rig.Boxes(rig.Host.Labels!.Placed);
        foreach (var c in vessels.LabelCandidates.ToArray())
        {
            var at = rig.Host.Camera.WorldToScreen(c.Anchor);
            taken.Add((at + new ScreenPoint(-12, -12), at + new ScreenPoint(12, 12)));
        }
        static bool Meet((ScreenPoint Min, ScreenPoint Max) a, (ScreenPoint Min, ScreenPoint Max) b) =>
            a.Min.X < b.Max.X && b.Min.X < a.Max.X && a.Min.Y < b.Max.Y && b.Min.Y < a.Max.Y;
        await Assert.That(names.Any(n => taken.Any(t => Meet(n, t)))).IsFalse();
        await Assert.That(names.Where((n, i) => names.Skip(i + 1).Any(o => Meet(n, o)))).IsEmpty();
    }

    [Test]
    public async Task A_Town_Whose_Place_An_Alarm_Takes_Moves_Aside_And_A_Village_Goes()
    {
        foreach (var (kind, stays) in new[] { ("town", true), ("village", false) })
        {
            var rig = new Rig().With(kind, "Cuxhaven").Settle();
            double y = rig.Boxes(rig.Names.Placed)[0].Min.Y;
            var alarm = new FakeLabelSource(new LabelCandidate(1, Rig.At(-20, 2), 0, 0, LabelAlign.Right, LabelPriority.Distress, LabelLook.Name, "201°T / 0.46 nm", 0));
            rig.Host.AddLabelSource(alarm);
            rig.Settle();
            await Assert.That(rig.Drawn.Count).IsEqualTo(stays ? 1 : 0);
            if (!stays) continue;
            await Assert.That(rig.Boxes(rig.Names.Placed)[0].Min.Y).IsEqualTo(y - MapNameList.AsidePx).Within(0.1);

            // Up is taken too, then every place.
            alarm.Set([.. alarm.LabelCandidates, alarm.LabelCandidates[0] with { Key = 2, OffsetYPx = -28, Priority = LabelPriority.NamedVessel }]);
            rig.Settle();
            await Assert.That(rig.Boxes(rig.Names.Placed)[0].Min.Y).IsEqualTo(y + MapNameList.AsidePx).Within(0.1);
            alarm.Set([.. alarm.LabelCandidates, alarm.LabelCandidates[0] with { Key = 3, OffsetYPx = 28, Priority = LabelPriority.NamedVessel }]);
            rig.Settle();
            await Assert.That(rig.Drawn).IsEmpty();
            alarm.Set();
            rig.Settle();
            await Assert.That(rig.Boxes(rig.Names.Placed)[0].Min.Y).IsEqualTo(y).Within(0.1);
        }
    }

    [Test]
    public async Task Hours_Of_Panning_Do_Not_Make_The_Texture_Grow_Past_Its_Limit()
    {
        var rig = new Rig();
        rig.Bridge.Dpr = 3;
        rig.Host.OnResize(rig.Bridge.Width, rig.Bridge.Height, 3);
        int tallest = 0;
        for (int i = 0; i < 6000; i++) rig.With("town", "A place of a long name " + i, -500 + i % 60 * 400, -370 + i / 60 * 30);
        for (int i = 0; i < 24; i++)
        {
            rig.Look(i * 900, i * 80);
            tallest = Math.Max(tallest, rig.Bridge.MapNameTexture.Height);
            await Assert.That(rig.Drawn.Count).IsGreaterThan(20);
        }
        await Assert.That(tallest).IsEqualTo(MapNames.MaxAtlasHeightPx);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task With_And_Without_Names_Every_Other_Label_Is_The_Same_In_Every_Frame(bool slow)
    {
        // A crowded harbour with its names on and off, frame by frame: vessels
        // that move and come, a CPA alarm, someone overboard, a pan, a zoom, a
        // turn. With a slow clock the labels take many frames to place.
        Rig with = Crowded(slow), without = Crowded(slow);
        without.Names.Dispose();
        var rng = new Random(7);
        var start = Enumerable.Range(1, 120).Select(i => Rig.At(rng.Next(-520, 520), rng.Next(-380, 380))).ToArray();
        var sources = new[] { with, without }.Select(r =>
        {
            var s = new FakeLabelSource();
            r.Host.AddLabelSource(s);
            return (Rig: r, Source: s);
        }).ToArray();
        int most = 0;
        for (int frame = 0; frame < 240; frame++)
        {
            foreach (var (rig, source) in sources)
            {
                if (frame % 7 == 3)
                {
                    var labels = start.Take(60 + frame / 4).Select((at, i) => Vessel(i + 10, new WorldPoint(at.X + frame * 2e-9 * (i % 5), at.Y))).ToList();
                    if (frame > 100) labels.Insert(0, Vessel(1, Rig.At(20, 30), LabelPriority.Danger, "Freya\n0.1nm  T -4′"));
                    if (frame > 150) labels.Insert(0, Vessel(2, Rig.At(-40, 60), LabelPriority.Distress, "MOB\n0:0" + frame % 7));
                    source.Set([.. labels]);
                }
                if (frame is > 40 and < 80) rig.Host.MoveCamera(static (camera, _) => camera.PanByScreen(9, 3), 0);
                if (frame is > 120 and < 150) rig.Host.MoveCamera(static (camera, f) => camera.SetZoom(13 + (f - 120) / 30.0), frame);
                if (frame is > 180 and < 200) rig.Host.MoveCamera(static (camera, f) => camera.SetBearing(f - 180), frame);
                rig.Bridge.StrayFrame();
                rig.Bridge.LoadAll();
            }
            var expected = without.Host.Labels!.Placed.ToArray().Select(Of).ToArray();
            await Assert.That(with.Host.Labels!.Placed.ToArray().Select(Of).ToArray()).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
            most = Math.Max(most, with.Drawn.Count);
        }
        await Assert.That(most).IsGreaterThan(20);
        await Assert.That(without.Drawn).IsEmpty();
        await Assert.That(with.Bridge.LabelsRasterised).IsEqualTo(without.Bridge.LabelsRasterised);

        static (string, WorldPoint, float, float, bool, bool) Of(PlacedLabel p) => (p.Text, p.Anchor, p.OffsetX, p.OffsetY, p.HasLeader, p.IsPending);
    }
}
