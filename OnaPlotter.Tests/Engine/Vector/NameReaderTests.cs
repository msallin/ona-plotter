using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="NameReader"/>: which names a tile has, where they belong
/// and in what words.</summary>
public class NameReaderTests
{
    private static readonly TileId Id = new(14, 8450, 5790);

    private static TileName[] Read(Action<MvtWriter> write, TileId? id = null, int quantum = int.MaxValue)
    {
        var tile = new MvtWriter();
        write(tile);
        return Read(tile.ToArray(), id ?? Id, quantum);
    }

    private static TileName[] Read(byte[] tile, TileId id, int quantum = int.MaxValue)
    {
        var index = new MvtTileIndex();
        if (MvtReader.Index(tile, index) != DecodeFailure.None) throw new InvalidOperationException("not a tile");
        var reader = new NameReader();
        reader.Start(id);
        for (int i = 0; !reader.Continue(tile, index, quantum); i++)
            if (i > 1_000_000) throw new InvalidOperationException("no end");
        return reader.Names.ToArray();
    }

    // Where a name is, in units of its tile.
    private static (double X, double Y) InTile(TileName name, TileId id) =>
        (Math.Round((name.Anchor.X * id.Dimension - id.X) * 4096, 3), Math.Round((name.Anchor.Y * id.Dimension - id.Y) * 4096, 3));

    private static (string, object)[] Named(string name, string kind, params (string, object)[] more) => [("class", kind), ("name", name), .. more];

    // --- What they say -------------------------------------------------------------------------

    [Test]
    [Arguments("Πειραιάς", "Piraeus", "Piraeus", "Piraeus", "Piraeus")]
    [Arguments("A Coruña", "A Coruña", "Corunna", null, "A Coruña")]
    // Several languages: the English name, not all of them.
    [Arguments("Golfe de Gascogne", "Golfe de Gascogne / Golfo de Vizcaya / Bay of Biscay/Bizkaiko golkoa", "Bay of Biscay", null, "Bay of Biscay")]
    [Arguments("Donostia / San Sebastián", "Donostia / San Sebastián", "San Sebastián", null, "San Sebastián")]
    [Arguments("Cangas de Onís / Cangues d'Onís", "Cangas de Onís / Cangues d'Onís", null, null, "Cangas de Onís")]
    [Arguments("Maritsa/Evros", "Maritsa/Evros", null, null, "Maritsa/Evros")]
    // No Latin name: what there is.
    [Arguments("Καματερό", null, null, "Kamatero", "Kamatero")]
    [Arguments("Κεντρικός Λιμένας", null, null, null, "Κεντρικός Λιμένας")]
    [Arguments("Local", " ", null, null, "Local")]
    [Arguments("A / B / C", null, null, null, "A")]
    // Nothing before the slash to take.
    [Arguments(" / Kilo", null, null, null, " / Kilo")]
    public async Task A_Name_Is_The_Places_Own_In_Latin_Letters(string local, string? latin, string? english, string? international, string shown)
    {
        List<(string, object)> tags = [("class", "town"), ("name", local)];
        if (latin is not null) tags.Add(("name:latin", latin));
        if (english is not null) tags.Add(("name:en", english));
        if (international is not null) tags.Add(("name_int", international));
        var names = Read(t => t.Layer("place", l => l.Points([5, 5], [.. tags])));
        await Assert.That(names.Select(n => n.Text)).IsEquivalentTo([shown]);
    }

    [Test]
    public async Task Only_Named_Features_Of_The_Classes_A_Chart_Has_Are_Read()
    {
        var names = Read(t => t
            .Layer("water", l => l.Polygon([TestRings.Rect(0, 0, 100, 100)], Named("no layer of names", "ocean")))
            .Layer("place", l => l
                .Points([1, 1], Named("Lugo", "city", ("rank", 22)))
                .Points([2, 2], Named("Vigo", "city", ("rank", 10)))
                .Points([3, 3], Named("Galicia", "state"))
                .Points([4, 4], ("class", "town"))
                .Points([5, 5], Named("Illa do Portelo", "island", ("rank", 12))))
            .Layer("poi", l => l
                .Points([6, 6], ("class", "harbor"), ("subclass", "marina"), ("name", "Marina Coruña"), ("rank", 611))
                .Points([7, 7], ("class", "harbor"), ("subclass", "dock"), ("name", "Peirao do Leste"), ("rank", 70_000))
                .Points([8, 8], ("class", "bench"), ("subclass", "bench"), ("name", "A bench"))
                .Points([9, 9], ("class", "ferry_terminal"), ("subclass", "ferry_terminal"), ("name", "Brücke 1"), ("rank", 946)))
            .Layer("place", l => l.Points([1, 1], ("name", "no class at all"))));

        await Assert.That(names.Select(n => (n.Text, n.Class, (int)n.Rank))).IsEquivalentTo([
            ("Lugo", NameClass.City, 22), ("Vigo", NameClass.MajorCity, 10), ("Illa do Portelo", NameClass.Island, 12),
            ("\u2693\uFE0E Marina Coruña", NameClass.Marina, 611), ("Peirao do Leste", NameClass.Dock, ushort.MaxValue),
            ("Brücke 1", NameClass.FerryTerminal, 946)]);
    }

    // As the tiles of the Abacos have them: a reserve's area and the point of
    // its name, an airstrip and a sailing club.
    [Test]
    public async Task Reserves_Airports_And_Sailing_Clubs_Are_Named()
    {
        var names = Read(t => t
            .Layer("park", l => l
                .Points([5, 5], Named("Fowl Cays National Park", "national_park"))
                .Points([6, 6], Named("Pine forest", "forest_reserve"))
                .Polygon([TestRings.Rect(0, 0, 90, 90)], Named("The area, not its point", "national_park")))
            .Layer("aerodrome_label", l => l.Points([7, 7], Named("Scotland Cay Airport", "other")))
            .Layer("poi", l => l.Points([8, 8], ("class", "sailing"), ("subclass", "sailing"), ("name", "Sailing Club"))));

        await Assert.That(names.Select(n => (n.Text, n.Class))).IsEquivalentTo([
            ("Fowl Cays National Park", NameClass.Park), ("\u2708\uFE0E Scotland Cay Airport", NameClass.Airport),
            ("Sailing Club", NameClass.Dock)]);
    }

    // The class of a reserve is as often the mapper's own words.
    [Test]
    public async Task A_Reserve_Is_Named_Whatever_Its_Class_Says_Unless_It_Is_No_Reserve_On_The_Water()
    {
        string[] reserves = ["National Wildlife Refuge", "Special Area of Conservation", "Ruhezone I/4", "Vogelschutzgebiet", "State Park", "national park"];
        var names = Read(t => t.Layer("park", l =>
        {
            foreach (var kind in reserves) l.Points([5, 5], Named(kind, kind));
            foreach (var kind in OsmBaseStyle.NotReserveClasses) l.Points([6, 6], Named(kind, kind));
            l.Points([7, 7], ("class", 7), ("name", "A number is no class"));
        }));

        await Assert.That(names.Select(n => (n.Text, n.Class))).IsEquivalentTo(reserves.Select(r => (r, NameClass.Park)));
    }

    [Test]
    public async Task A_Harbour_Master_Is_Named_Without_The_Anchor_Of_A_Harbour()
    {
        var names = Read(t => t.Layer("poi", l => l.Points([5, 5], ("class", "office"), ("subclass", "harbour_master"), ("name", "Capitainerie"))));

        await Assert.That(names.Select(n => (n.Text, n.Class))).IsEquivalentTo([("Capitainerie", NameClass.Dock)]);
    }

    [Test]
    public async Task Each_Kind_Of_Feature_Gives_Its_Class_Of_Name()
    {
        (string Layer, string Key, string Value, NameClass Class)[] kinds =
        [
            ("place", "class", "city", NameClass.City), ("place", "class", "town", NameClass.Town),
            ("place", "class", "village", NameClass.Village), ("place", "class", "island", NameClass.Island),
            ("place", "class", "suburb", NameClass.Suburb), ("place", "class", "quarter", NameClass.Suburb),
            ("place", "class", "neighbourhood", NameClass.Hamlet), ("place", "class", "hamlet", NameClass.Hamlet),
            ("place", "class", "isolated_dwelling", NameClass.Hamlet), ("water_name", "class", "ocean", NameClass.Sea),
            ("water_name", "class", "sea", NameClass.Sea), ("water_name", "class", "bay", NameClass.Bay),
            ("water_name", "class", "strait", NameClass.Strait), ("water_name", "class", "lake", NameClass.Lake),
            ("waterway", "class", "river", NameClass.River), ("waterway", "class", "canal", NameClass.Canal),
            ("poi", "subclass", "marina", NameClass.Marina), ("poi", "subclass", "harbour", NameClass.Harbour),
            ("poi", "subclass", "dock", NameClass.Dock), ("poi", "subclass", "sailing", NameClass.Dock),
            ("poi", "subclass", "harbour_master", NameClass.Dock), ("poi", "subclass", "ferry_terminal", NameClass.FerryTerminal),
            ("park", "class", "nature_reserve", NameClass.Park), ("aerodrome_label", "class", "international", NameClass.Airport),
            ("aerodrome_label", "class", "public", NameClass.Airport), ("aerodrome_label", "class", "regional", NameClass.Airport),
            ("aerodrome_label", "class", "military", NameClass.Airport), ("aerodrome_label", "class", "private", NameClass.Airport),
            ("aerodrome_label", "class", "other", NameClass.Airport),
        ];
        foreach (var (layer, key, value, kind) in kinds)
        {
            var names = Read(t => t.Layer(layer, l => l.Points([5, 5], (key, value), ("name", "N"), ("rank", 20)))
                .Layer("water", l => l.Polygon([TestRings.Rect(0, 0, 9, 9)])));
            await Assert.That(names.Select(n => n.Class)).IsEquivalentTo([kind]).Because($"{layer} {value}");
        }
    }

    [Test]
    [Arguments("place", "class", "continent")]
    [Arguments("water_name", "class", "pond")]
    [Arguments("waterway", "class", "ditch")]
    [Arguments("poi", "subclass", "cafe")]
    [Arguments("aerodrome_label", "class", "heliport")]
    public async Task A_Feature_Of_Another_Kind_Has_No_Name(string layer, string key, string value) =>
        await Assert.That(Read(t => t.Layer(layer, l => l.Points([5, 5], (key, value), ("name", "N"))))).IsEmpty();

    [Test]
    public async Task Every_Class_Has_A_Look()
    {
        foreach (var kind in Enum.GetValues<NameClass>()) await Assert.That(OsmBaseNames.Of(kind).Most).IsGreaterThan(0);
        await Assert.That(() => OsmBaseNames.Of((NameClass)200)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(8, "Kiel|Laboe|Fehmarn")]
    [Arguments(10, "Kiel|Laboe|Fehmarn|Schilksee|Kleiner Belt")]
    [Arguments(13, "Kiel|Laboe|Fehmarn|Schilksee|Kleiner Belt|Holm|Am Hafen|Seegarten")]
    // The last zoom with data is shown at every one after it.
    [Arguments(14, "Kiel|Laboe|Fehmarn|Schilksee|Kleiner Belt|Holm|Am Hafen|Seegarten|Reventlou")]
    public async Task A_Tile_Keeps_The_Names_Its_Zoom_Shows(int zoom, string names)
    {
        var read = Read(t => t
            .Layer("place", l => l.Points([1, 1], Named("Kiel", "city")).Points([1, 1], Named("Laboe", "town")).Points([1, 1], Named("Fehmarn", "island"))
                .Points([1, 1], Named("Schilksee", "village")))
            .Layer("water_name", l => l.Points([1, 1], Named("Kleiner Belt", "strait")))
            .Layer("place", l => l.Points([1, 1], Named("Holm", "suburb")).Points([1, 1], Named("Am Hafen", "hamlet")))
            .Layer("water_name", l => l.Points([1, 1], Named("Seegarten", "lake")))
            .Layer("poi", l => l.Points([1, 1], ("subclass", "ferry_terminal"), ("name", "Reventlou"))), new TileId(zoom, 1, 1));
        await Assert.That(string.Join('|', read.Select(n => n.Text))).IsEqualTo(names);
    }

    // --- Where they are ------------------------------------------------------------------------

    [Test]
    public async Task A_Point_Belongs_To_The_Tile_It_Is_In_Alone()
    {
        var names = Read(t => t.Layer("place", l =>
        {
            int i = 0;
            foreach (int[] p in (int[][])[[0, 0], [4095, 4095], [4096, 5], [5, 4096], [-1, 5], [5, -1]])
                l.Points(p, Named("P" + i++, "town"));
        }));
        await Assert.That(names.Select(n => n.Text)).IsEquivalentTo(["P0", "P1"]);
        await Assert.That(InTile(names[1], Id)).IsEqualTo((4095d, 4095d));
    }

    [Test]
    public async Task A_Bay_Is_Named_By_The_One_Tile_With_The_Middle_Of_Its_Line()
    {
        // Three quarters of the way in the first tile, by the many points it
        // has there, and yet the middle is in the next.
        int[] first = [0, 100, 100, 100, 200, 100, 300, 100, 10_000, 100];
        int[] next = [.. first.Select((v, i) => i % 2 == 0 ? v - 4096 : v)];
        var west = Read(t => t.Layer("water_name", l => l.Line([first], Named("Ría", "bay"))));
        var id = Id with { X = Id.X + 1 };
        var east = Read(t => t.Layer("water_name", l => l.Line([next], Named("Ría", "bay"))), id);
        await Assert.That(west).IsEmpty();
        await Assert.That(InTile(east.Single(), id)).IsEqualTo((904d, 100d));
        await Assert.That((double)east[0].Length).IsEqualTo(10_000 / 4096.0 / 16384).Within(1e-8);
    }

    [Test]
    public async Task A_Line_Of_Two_Points_Is_Named_In_The_Middle_Of_It()
    {
        // Neither end is in the tile.
        var names = Read(t => t.Layer("water_name", l => l.Line([[-1000, -1000, 5000, 5000]], Named("Sound", "strait"))));
        await Assert.That(InTile(names.Single(), Id)).IsEqualTo((2000d, 2000d));
    }

    [Test]
    public async Task A_River_Is_Named_In_The_Middle_Of_What_The_Tile_Has_Of_It()
    {
        // From the margin in at the west, down, and out at the south.
        var names = Read(t => t.Layer("waterway", l => l
            .Line([[-1200, 1000, 3000, 1000, 3000, 4160]], Named("Elbe", "river"))
            .Line([[0, 0, 100, 0], [0, 50, 1000, 50]], Named("Alster", "river"))
            .Line([[-100, 0, -50, 4000]], Named("in the margin alone", "canal"))));
        await Assert.That(names.Select(n => n.Text)).IsEquivalentTo(["Elbe", "Alster"]);
        // 3000 across and 3096 down: 48 past the corner.
        await Assert.That(InTile(names[0], Id)).IsEqualTo((3000d, 1048d));
        await Assert.That((double)names[0].Length).IsEqualTo(6096 / 4096.0 / 16384).Within(1e-8);
        // Of two pieces the longer one.
        await Assert.That(InTile(names[1], Id)).IsEqualTo((500d, 50d));
    }

    // The tile's side is the tile's; the margin past it is not.
    [Test]
    public async Task A_River_Along_A_Side_Of_The_Tile_Is_Named()
    {
        var names = Read(t => t.Layer("waterway", l => l
            .Line([[0, 0, 0, 1000]], Named("West", "river"))
            .Line([[4096, 0, 4096, 1000]], Named("East", "river"))
            .Line([[-50, 0, -50, 1000]], Named("Beside", "river"))));

        await Assert.That(names.Select(n => n.Text)).IsEquivalentTo(["West", "East"]);
    }

    [Test]
    public async Task A_River_Without_Banks_On_The_Map_Is_A_Brook()
    {
        static void World(MvtWriter t) => t
            .Layer("waterway", l => l
                .Line([[0, 1000, 4096, 1000]], Named("Elbe", "river"))
                .Line([[0, 2000, 4096, 2000]], Named("Alster", "river"))
                .Line([[0, 3000, 4096, 3000]], Named("Vorhafen", "canal"))
                .Line([[0, 3500, 4096, 3500]], Named("Ditch", "canal"))
                .Line([[0, 1050, 1000, 1050]], Named("Round the island", "river")))
            .Layer("place", l => l.Points([5, 5], Named("Town", "town")))
            // The rivers' areas come after their lines, in other units, with an
            // island where the last one's middle is.
            .Layer("water", l => l
                .Polygon([TestRings.Rect(0, 900, 4096, 1100), TestRings.Reversed(TestRings.Rect(400, 1020, 600, 1090))], ("class", "river"))
                .Line([[0, 2000, 4096, 2000]], ("class", "river")))
            .Layer("water", l => l.Polygon([TestRings.Rect(0, 1450, 2048, 1550)], ("class", "ocean")), extent: 2048);
        static string Kinds(TileName[] names) => string.Join(' ', names.Select(n => $"{n.Text}:{n.Class}"));

        await Assert.That(Kinds(Read(World))).IsEqualTo(
            "Elbe:River Alster:Brook Vorhafen:Canal Ditch:Brook Round the island:Brook Town:Town");
        await Assert.That(Read(World, quantum: 1)).IsEquivalentTo(Read(World));
        // Brooks have names close up only; the canal is shown at no such zoom.
        await Assert.That(Kinds(Read(World, new TileId(10, 5, 5)))).IsEqualTo("Elbe:River Town:Town");
        await Assert.That(Kinds(Read(World, new TileId(RiverAreas.FirstZoom, 5, 5)))).IsEqualTo("Elbe:River Town:Town");
        // Tiles of small scale have the great rivers, and few of their banks.
        await Assert.That(Kinds(Read(World, new TileId(8, 5, 5)))).IsEqualTo(
            "Elbe:River Alster:River Round the island:River Town:Town");
    }

    [Test]
    public async Task A_River_Is_Told_Only_By_An_Area_It_Lies_In()
    {
        // The area is a triangle with a hole, its box the whole tile.
        static void World(MvtWriter t) => t
            .Layer("waterway", l => l
                .Line([[0, 100, 200, 100]], Named("In it", "river"))
                .Line([[3000, 3900, 3200, 3900]], Named("In its box alone", "river"))
                .Line([[900, 500, 1100, 500]], Named("In its hole", "river")))
            .Layer("water", l => l.Polygon([[0, 0, 4096, 0, 0, 4096], TestRings.Reversed(TestRings.Rect(800, 300, 1200, 700))], ("class", "river")));

        await Assert.That(string.Join(' ', Read(World).Select(n => n.Class))).IsEqualTo("River Brook Brook");
    }

    // Each is named in the middle of its short line.
    private static string Classes(Action<MvtWriter> water, params (int X, int Y)[] rivers) => string.Join(' ', Read(t =>
    {
        t.Layer("waterway", l =>
        {
            foreach (var (x, y) in rivers) l.Line([[x - 100, y, x + 100, y]], Named($"{x},{y}", "river"));
        });
        water(t);
    }).Select(n => n.Class));

    // Its corners west and east of its middle are on the ray from there.
    [Test]
    public async Task A_River_Is_In_A_Slanted_Area_Only_Inside_Its_Edges()
    {
        string classes = Classes(t => t.Layer("water", l => l.Polygon([[2000, 1000, 3000, 2000, 2000, 3000, 1000, 2000]])),
            (2000, 2000), (1200, 1200));

        await Assert.That(classes).IsEqualTo("River Brook");
    }

    [Test]
    public async Task A_River_On_The_West_Or_North_Edge_Of_An_Area_Is_In_It()
    {
        string classes = Classes(t => t.Layer("water", l => l.Polygon([TestRings.Rect(800, 3000, 1200, 3400)])),
            (800, 3200), (1000, 3000));

        await Assert.That(classes).IsEqualTo("River River");
    }

    [Test]
    public async Task A_Line_Around_A_River_Is_No_Area()
    {
        string classes = Classes(t => t.Layer("water", l => l.Line([[0, 0, 900, 0, 900, 900, 0, 900, 0, 0]])), (500, 500));

        await Assert.That(classes).IsEqualTo("Brook");
    }

    [Test]
    public async Task A_River_Found_In_Two_Areas_Counts_Once()
    {
        string classes = Classes(t => t.Layer("water", l => l
            .Polygon([TestRings.Rect(0, 0, 400, 400)])
            .Polygon([TestRings.Rect(0, 0, 500, 500)])
            .Polygon([TestRings.Rect(0, 2900, 400, 3100)])), (200, 200), (200, 3000));

        await Assert.That(classes).IsEqualTo("River River");
    }

    // A comb of corners around the river, of exactly so many bytes: a corner is
    // two, or three with a long step, and one long step at the end makes the
    // count odd.
    [Test]
    [Arguments(0, "River")]
    [Arguments(1, "Brook")]
    public async Task An_Area_Of_More_Than_32_KiB_Is_Passed_Over(int over, string kind)
    {
        static byte[] Area(int corners, int longSteps, bool isOdd = false)
        {
            var ring = new List<int> { 0, 0 };
            for (int i = 1; i <= corners; i++) ring.AddRange([i % 2 == 0 ? 0 : i <= 2 * longSteps ? 100 : 1, i / 8]);
            ring.AddRange([4000, corners / 8, 4000, 0]);
            if (isOdd) ring.AddRange([3900, 0]);
            return new MvtWriter().Layer("water", l => l.Polygon([[.. ring]])).ToArray();
        }
        static int Bytes(byte[] tile)
        {
            var index = new MvtTileIndex();
            MvtReader.Index(tile, index);
            return index.Feature(0, 0).Length;
        }
        int target = 32 * 1024 + over;
        int corners = 16_000;
        while (Bytes(Area(corners + 8, 0)) <= target - 8) corners += 8;
        bool isOdd = (target - Bytes(Area(corners, 0))) % 2 != 0;
        byte[] area = Area(corners, (target - Bytes(Area(corners, 0, isOdd))) / 2, isOdd);
        await Assert.That(Bytes(area)).IsEqualTo(target);
        byte[] river = new MvtWriter().Layer("waterway", l => l.Line([[1900, 100, 2100, 100]], Named("Elbe", "river"))).ToArray();

        var names = Read([.. river, .. area], Id);

        await Assert.That(string.Join(' ', names.Select(n => n.Class))).IsEqualTo(kind);
    }

    // Far more than a real tile has.
    [Test]
    public async Task Of_The_Rivers_Of_One_Tile_The_First_128_Are_Looked_For_In_The_Areas()
    {
        var names = Read(t => t
            .Layer("waterway", l =>
            {
                for (int i = 0; i < 130; i++) l.Line([[0, 100 + 10 * i, 200, 100 + 10 * i]], Named($"River {i}", "river"));
            })
            .Layer("water", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("class", "river"))));

        await Assert.That(names.Where(n => n.Class == NameClass.Brook).Select(n => n.Text)).IsEquivalentTo(["River 128", "River 129"]);
        await Assert.That(names.Length).IsEqualTo(130);
    }

    [Test]
    public async Task Areas_Are_Looked_At_Only_While_A_River_Lacks_One()
    {
        // The river's name is in every area, the brook's in none.
        byte[] tile = new MvtWriter()
            .Layer("waterway", l => l.Line([[0, 100, 200, 100]], Named("Elbe", "river")))
            .Layer("water", l => { for (int i = 0; i < 1_000; i++) l.Polygon([TestRings.Rect(0, 0, 400, 400)], ("class", "river")); })
            .ToArray();
        byte[] brook = new MvtWriter().Layer("waterway", l => l.Line([[0, 100, 200, 100]], Named("Ditch", "river"))).ToArray();
        var reader = new NameReader();
        int Steps(byte[] bytes, TileId id)
        {
            var index = new MvtTileIndex();
            MvtReader.Index(bytes, index);
            reader.Start(id);
            int steps = 1;
            while (!reader.Continue(bytes, index, 2_000)) steps++;
            return steps;
        }

        await Assert.That(Steps(tile, Id)).IsEqualTo(1);
        // Nor in a tile of small scale, whatever the tile before it lacked.
        Steps(brook, Id);
        await Assert.That(Steps(tile, new TileId(8, 5, 5))).IsEqualTo(1);
    }

    // --- Keys ----------------------------------------------------------------------------------

    [Test]
    public async Task A_Place_Has_One_Key_In_The_Tiles_Of_Every_Zoom()
    {
        static byte[] Town(int x, int y, string name) => new MvtWriter().Layer("place", l => l.Points([x, y], Named(name, "town"))).ToArray();
        var parent = Read(Town(1025, 2051, "Kiel"), new TileId(8, 100, 80))[0];
        var child = Read(Town(2050, 6, "Kiel"), new TileId(9, 200, 161))[0];
        var other = Read(Town(1025, 2051, "Laboe"), new TileId(8, 100, 80))[0];
        var elsewhere = Read(Town(3000, 2051, "Kiel"), new TileId(8, 100, 80))[0];
        var south = Read(Town(1025, 4000, "Kiel"), new TileId(8, 100, 80))[0];
        await Assert.That(south.Key).IsNotEqualTo(parent.Key);
        await Assert.That(child.Key).IsEqualTo(parent.Key);
        await Assert.That(other.Key).IsNotEqualTo(parent.Key);
        await Assert.That(elsewhere.Key).IsNotEqualTo(parent.Key);
        await Assert.That(elsewhere.TextKey).IsEqualTo(parent.TextKey);
    }

    // --- Tiles made to do harm ----------------------------------------------------------------

    [Test]
    public async Task What_Is_Far_Larger_Than_Real_Tiles_Have_It_Goes_Without_Its_Name()
    {
        string longest = new('a', NameReader.MaxTextBytes);
        var line = Enumerable.Range(0, NameReader.MaxFeatureBytes / 2).SelectMany(i => new[] { i % 4000, 100 + i % 2 }).ToArray();
        var names = Read(t => t
            .Layer("place", l => l.Points([1, 1], Named(longest, "town")).Points([2, 2], Named(longest + "a", "town"))
                .Points([3, 3], Named(new string('b', 1_000_000), "town", ("name:en", "Short"))))
            .Layer("water_name", l => l.Line([line], Named("Too many points", "bay")).Line([[0, 0, 900, 0]], Named("Bay", "bay")))
            .Layer("place", l =>
            {
                for (int i = 0; i <= NameReader.MaxKeys; i++) l.Tag("name:" + i, "x");
                l.Points([1, 1], Named("Too many keys", "town"));
            }));
        await Assert.That(names.Select(n => n.Text)).IsEquivalentTo([longest, "Short", "Bay"]);
    }

    [Test]
    public async Task The_Largest_Feature_And_Key_Table_There_May_Be_Are_Read()
    {
        static ProtoWriter Town() => new ProtoWriter().Packed(2, [0u, 0, 1, 1]).Varint(3, 1)
            .Packed(4, [MvtWriter.Command(1, 1), 2, 2]);
        // Padded with a field no reader knows.
        byte[] feature = Town().Bytes(9, new byte[NameReader.MaxFeatureBytes - Town().Length - 3]).ToArray();
        await Assert.That(feature.Length).IsEqualTo(NameReader.MaxFeatureBytes);

        var names = Read(t => t
            .Layer("place", l => l.Tag("class", "town").Tag("name", "Large").Message(feature))
            .Layer("place", l =>
            {
                for (int i = 0; i < NameReader.MaxKeys - 2; i++) l.Tag("name:" + i, "x");
                l.Points([1, 1], Named("Many keys", "town"));
            }));

        await Assert.That(names.Select(n => n.Text)).IsEquivalentTo(["Large", "Many keys"]);
    }

    // A key has its own meaning in each layer.
    [Test]
    public async Task The_Keys_Of_One_Layer_Mean_Nothing_In_The_Next()
    {
        var names = Read(t => t
            .Layer("place", l => l.Points([1, 1], Named("First", "town", ("rank", 3))))
            .Layer("place", l => l.Points([2, 2], Named("Second", "town", ("height", 500)))));

        await Assert.That(names.Select(n => (n.Text, (int)n.Rank))).IsEquivalentTo([("First", 3), ("Second", 0)]);
    }

    // How many calls a tile takes at so much work a call.
    private static int Steps(byte[] tile, int quantum)
    {
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        var reader = new NameReader();
        reader.Start(Id);
        int calls = 1;
        while (!reader.Continue(tile, index, quantum) && calls < 1000) calls++;
        return calls;
    }

    [Test]
    public async Task A_Step_Reads_No_More_Than_Its_Share()
    {
        // A layer costs 8 and one for each key.
        var layers = new MvtWriter();
        for (int i = 0; i < 6; i++)
            layers.Layer("building", l =>
            {
                for (int key = 0; key < 100; key++) l.Tag($"k{key}", 1);
            });
        await Assert.That(Steps(layers.ToArray(), 2 * 108)).IsEqualTo(3);

        // A feature costs 8 and one for each 4 bytes of it.
        int[] points = [.. Enumerable.Range(0, 2000)];
        byte[] tile = new MvtWriter().Layer("place", l =>
        {
            for (int i = 0; i < 10; i++) l.Points(points, Named("Town", "town"));
        }).ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        await Assert.That(Steps(tile, 2 * (8 + index.Feature(0, 0).Length / 4))).IsEqualTo(5);
    }

    [Test]
    public async Task A_Tile_Of_A_Hundred_Thousand_Features_Is_Read_In_Many_Steps_And_Keeps_A_Thousand_Names()
    {
        var town = Named("Town", "town");
        var write = new MvtWriter().Layer("place", l => { for (int i = 0; i < 100_000; i++) l.Points([i % 4096, i / 4096], town); });
        await Assert.That(Read(write.ToArray(), Id).Length).IsEqualTo(NameReader.MaxNames);

        // None of them is taken, and the reader looks at them all.
        byte[] tile = new MvtWriter().Layer("poi", l => { for (int i = 0; i < 100_000; i++) l.Points([1, 1], ("subclass", "bench")); }).ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        var reader = new NameReader();
        reader.Start(Id);
        int steps = 1;
        while (!reader.Continue(tile, index, 2_000)) steps++;
        await Assert.That(steps).IsGreaterThan(300);
        await Assert.That(reader.Names.Length).IsEqualTo(0);
    }

    [Test]
    public async Task A_Feature_That_Does_Not_Read_Or_Is_No_Point_Or_Line_Has_No_Name()
    {
        var names = Read(t => t.Layer("place", l => l
            .Points([1, 1], Named("Before", "town"))
            // A value and a key past the tables, half a pair, and a number of five bytes.
            .Message(new ProtoWriter().Packed(2, [0, 900]).Varint(3, 1).ToArray())
            .Message(new ProtoWriter().Packed(2, [900, 0]).Varint(3, 1).ToArray())
            .Message(new ProtoWriter().Packed(2, [0]).Varint(3, 1).ToArray())
            .Message(new ProtoWriter().Packed(2, [1u << 30, 0]).Varint(3, 1).ToArray())
            .Message(new ProtoWriter().Packed(2, [0, 0]).Varint(3, 9).ToArray())
            .Message(new ProtoWriter().Varint(2, 1).ToArray())
            .Points([2, 2], Named("After", "town"))
            .Feature(MvtGeometryType.Point, [], Named("Nowhere", "town"))
            // The class reads, the geometry does not.
            .Feature(MvtGeometryType.Point, [MvtWriter.Command(1, 5), 2, 2], Named("Damaged", "town"))
            .Polygon([TestRings.Rect(0, 0, 9, 9)], Named("An area", "town"))));
        await Assert.That(names.Select(n => n.Text)).IsEquivalentTo(["Before", "After"]);
    }

    [Test]
    public async Task Damaged_Tiles_Have_Fewer_Names_Or_Others_And_Never_Throw()
    {
        // A harbour's tile, whole and in small steps, with bytes flipped, cut,
        // repeated and inserted.
        byte[] sound = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "mvt", "14-8588-5270.pbf"));
        byte[] small = new MvtWriter()
            .Layer("water", l => l.Polygon([TestRings.Rect(0, 900, 4096, 1100), TestRings.Reversed(TestRings.Rect(400, 1020, 600, 1090))], ("class", "river")))
            .Layer("waterway", l => l.Line([[0, 1000, 4096, 1000], [5, 5, 9, 9]], Named("Elbe", "river")).Line([[0, 1, 9, 9]], Named("Vorhafen", "canal")))
            .Layer("place", l => l.Points([5, 5, 9, 9], Named("Town", "town", ("rank", 3.5), ("name:latin", "Town"), ("name:en", 7))))
            .ToArray();
        var index = new MvtTileIndex();
        var reader = new NameReader();
        int read = 0, named = 0;
        for (int seed = 0; seed < 2_000; seed++)
        {
            var rng = new Random(seed);
            byte[] tile = MvtReaderFuzzTests.Damage(rng, seed % 20 == 0 ? sound : small);
            try
            {
                if (MvtReader.Index(tile, index) != DecodeFailure.None) continue;
                read++;
                reader.Start(Id);
                while (!reader.Continue(tile, index, seed % 2 == 0 ? 1 : 2_000)) { }
                foreach (var name in reader.Names.ToArray())
                {
                    named++;
                    if (name.Text.Length == 0 || !double.IsFinite(name.Anchor.X + name.Anchor.Y + name.Length)) Assert.Fail($"seed {seed}: {name}");
                }
            }
            catch (Exception ex) when (ex is not TUnit.Assertions.Exceptions.AssertionException) { Assert.Fail($"seed {seed}: {ex}"); }
        }
        await Assert.That(read).IsGreaterThan(200);
        await Assert.That(named).IsGreaterThan(300);
    }

    // --- Real tiles ----------------------------------------------------------------------------

    [Test]
    public async Task The_Harbour_Of_Cuxhaven_Has_Its_Names_However_The_Reading_Is_Divided()
    {
        byte[] tile = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "mvt", "14-8588-5270.pbf"));
        var id = new TileId(14, 8588, 5270);
        var names = Read(tile, id);
        string[] Of(NameClass kind) => [.. names.Where(n => n.Class == kind).Select(n => n.Text)];

        // The town's own point is in the tile to the west.
        await Assert.That(Of(NameClass.Town)).IsEmpty();
        await Assert.That(Of(NameClass.Suburb)).Contains("City Marina Cuxhaven");
        await Assert.That(Of(NameClass.Marina)).IsEquivalentTo(["\u2693\uFE0E Marina Cuxhaven", "\u2693\uFE0E Jachthafen", "\u2693\uFE0E LCF - Hafenanlage Amerikahafen"]);
        await Assert.That(Of(NameClass.River)).IsEquivalentTo(["Elbe"]);
        await Assert.That(Of(NameClass.Lake)).Contains("Marina Cuxhaven").And.Contains("Alter Fischereihafen");
        await Assert.That(names.Length).IsLessThan(80);
        await Assert.That(names.All(n => n.Anchor.X * id.Dimension >= id.X && n.Anchor.X * id.Dimension <= id.X + 1)).IsTrue();
        await Assert.That(Read(tile, id, quantum: 1)).IsEquivalentTo(names);
    }
}
