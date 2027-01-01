using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Models;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Engine.Layers.Charts;
using System.Globalization;
using OnaPlotter.Engine.Layers.Forecast;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The small render parts: the record layouts (and that
/// <c>glPrograms.js</c> reads the same offsets), colour packing, batch
/// handles and coverage groups, the sprite atlas bookkeeping, the camera fit,
/// and polyline records and hit tests.
/// </summary>
public class RenderPartsTests
{
    private static string ReadJs(string name) =>
        RepoFiles.Read("OnaPlotter", "wwwroot", "js", "gl", name);

    // --- Colour --------------------------------------------------------------------------

    [Test]
    public async Task Rgba_Packs_In_Memory_Order_And_Round_Trips()
    {
        var c = new Rgba(0x11, 0x22, 0x33, 0x44);

        await Assert.That(c.Packed).IsEqualTo(0x44332211);
        await Assert.That(Rgba.FromPacked(c.Packed)).IsEqualTo(c);
        await Assert.That(Rgba.FromPacked(new Rgba(1, 2, 3, 255).Packed)).IsEqualTo(new Rgba(1, 2, 3, 255));
        await Assert.That(BitConverter.GetBytes(c.Packed)).IsEquivalentTo(new byte[] { 0x11, 0x22, 0x33, 0x44 }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0.55, 140)]
    [Arguments(0.0, 0)]
    [Arguments(1.0, 255)]
    [Arguments(-1.0, 0)]
    [Arguments(2.0, 255)]
    [Arguments(double.NaN, 255)]
    public async Task WithOpacity_Scales_Alpha_Clamped(double opacity, int alpha)
    {
        await Assert.That((int)Rgba.White.WithOpacity(opacity).A).IsEqualTo(alpha);
    }

    // --- Record layouts -----------------------------------------------------------------

    [Test]
    public async Task A_Tile_Record_Holds_Its_Texture_Id_Bits_Exactly()
    {
        var r = new float[QuadRecord.Floats];
        // An id whose bits are a NaN pattern must survive untouched.
        int id = unchecked((int)0x7FC00001);

        QuadRecord.WriteTile(r, id, 1.5f, 2.5f, 0.25f, Rgba.White.WithOpacity(0.5));

        var ints = MemoryMarshal.Cast<float, int>(r).ToArray();
        await Assert.That(ints[QuadRecord.Texture]).IsEqualTo(id);
        await Assert.That(ints[QuadRecord.Color]).IsEqualTo(Rgba.White.WithOpacity(0.5).Packed);
        await Assert.That(r[QuadRecord.W]).IsEqualTo(0.25f);
        await Assert.That(r[QuadRecord.U1]).IsEqualTo(1f);
        await Assert.That(r[QuadRecord.OffsetW]).IsEqualTo(0f);
    }

    [Test]
    [Arguments(-1, 2 * TriangleVertex.Floats)]
    [Arguments(IndexedTriangles.MaxVertices + 1, 3)]
    [Arguments(3, -1)]
    public async Task A_Block_Of_Triangles_With_Impossible_Counts_Is_Refused_Though_Its_Length_Fits(int vertices, int indices)
    {
        var block = new float[IndexedTriangles.Floats(vertices, indices)];
        MemoryMarshal.Cast<float, int>(block)[IndexedTriangles.VertexCount] = vertices;
        MemoryMarshal.Cast<float, int>(block)[IndexedTriangles.IndexCount] = indices;
        var scene = new SceneBuffers();
        var fill = scene.Create(SceneSlot.BaseCharts, BatchKind.IndexedTriangles);

        await Assert.That(() => scene.Set(fill, default, block)).Throws<ArgumentException>();
    }

    [Test]
    [Arguments(0, 4, true)]
    [Arguments(4, 0, true)]
    [Arguments(4, 4, false)]
    public async Task A_Rect_Without_A_Width_Or_A_Height_Is_Empty(float width, float height, bool isEmpty)
    {
        await Assert.That(new AtlasRect(0, 0, 1, 1, width, height).IsEmpty).IsEqualTo(isEmpty);
    }

    // The buffer is used again, after quads that had a rotation and offsets.
    [Test]
    public async Task A_Tile_Record_Keeps_Nothing_Of_What_Was_There()
    {
        var clean = new float[QuadRecord.Floats];
        var used = Enumerable.Repeat(7f, QuadRecord.Floats).ToArray();

        QuadRecord.WriteTile(clean, 3, 1, 2, 4, Rgba.White);
        QuadRecord.WriteTile(used, 3, 1, 2, 4, Rgba.White);

        await Assert.That(used).IsEquivalentTo(clean, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Sprite_Record_Is_Centred_On_Its_Anchor_Plus_Offset()
    {
        var r = new float[QuadRecord.Floats];
        var rect = new AtlasRect(0.1f, 0.2f, 0.3f, 0.4f, 20, 10);

        QuadRecord.WriteSprite(r, 3, 4, rect, 0, 15, 1.25f, northUp: true, Rgba.Black);

        await Assert.That(MemoryMarshal.Cast<float, int>(r)[QuadRecord.Texture]).IsEqualTo(QuadRecord.AtlasTexture);
        await Assert.That(r[QuadRecord.OffsetX]).IsEqualTo(-10f);
        await Assert.That(r[QuadRecord.OffsetY]).IsEqualTo(10f);
        await Assert.That(r[QuadRecord.OffsetW]).IsEqualTo(20f);
        await Assert.That(r[QuadRecord.Rotation]).IsEqualTo(1.25f);
        await Assert.That(r[QuadRecord.NorthUp]).IsEqualTo(1f);
        await Assert.That(r[QuadRecord.W]).IsEqualTo(0f);
        await Assert.That(r[QuadRecord.V1]).IsEqualTo(0.4f);
    }

    [Test]
    public async Task The_Renderer_Reads_The_Same_Layouts()
    {
        // glPrograms.js: strides and each attribute's first float.
        var js = ReadJs("glPrograms.js");
        int Const(string name) => int.Parse(Regex.Match(js, $@"export const {name} = (-?\d+);").Groups[1].Value);
        int Offset(string attr)
        {
            var field = Regex.Matches(js, $@"\['{attr}', \d, \w+, \w+, (\w+)\]")[0].Groups[1].Value;
            return int.TryParse(field, out var index) ? index : Const(field);
        }

        await Assert.That(Const("QUAD_FLOATS")).IsEqualTo(QuadRecord.Floats);
        await Assert.That(Const("QUAD_TEXTURE")).IsEqualTo(QuadRecord.Texture);
        await Assert.That(Const("ATLAS_TEXTURE")).IsEqualTo(QuadRecord.AtlasTexture);
        await Assert.That(Const("LINE_FLOATS")).IsEqualTo(LineRecord.Floats);
        await Assert.That(Const("TRI_FLOATS")).IsEqualTo(TriangleVertex.Floats);
        await Assert.That(Const("BATCH_QUADS")).IsEqualTo((int)BatchKind.TexturedQuads);
        await Assert.That(Const("BATCH_LINES")).IsEqualTo((int)BatchKind.Lines);
        await Assert.That(Const("BATCH_TRIANGLES")).IsEqualTo((int)BatchKind.Triangles);
        await Assert.That(Const("BATCH_RADAR")).IsEqualTo((int)BatchKind.RadarPolar);
        await Assert.That(Const("BATCH_INDEXED_TRIANGLES")).IsEqualTo((int)BatchKind.IndexedTriangles);
        await Assert.That(Const("INDEXED_VERTEX_COUNT")).IsEqualTo(IndexedTriangles.VertexCount);
        await Assert.That(Const("INDEXED_INDEX_COUNT")).IsEqualTo(IndexedTriangles.IndexCount);
        await Assert.That(Const("INDEXED_HEADER_FLOATS")).IsEqualTo(IndexedTriangles.HeaderFloats);
        await Assert.That(Enum.GetValues<BatchKind>().Length).IsEqualTo(Regex.Matches(js, @"export const BATCH_\w+ =").Count);
        await Assert.That(Const("RADAR_FLOATS")).IsEqualTo(RadarRecord.Floats);
        await Assert.That(Const("RADAR_LUT")).IsEqualTo(RadarRecord.Lut);
        await Assert.That(Const("RADAR_PART0")).IsEqualTo(RadarRecord.Part0);
        await Assert.That(Const("RADAR_SPOKES")).IsEqualTo(RadarRecord.Spokes);
        await Assert.That(Const("RADAR_CELLS")).IsEqualTo(RadarRecord.Cells);
        await Assert.That(Const("RADAR_ROWS_PER_PART")).IsEqualTo(RadarRecord.RowsPerPart);
        await Assert.That(Const("RADAR_TRIM")).IsEqualTo(RadarRecord.TrimSpokes);
        await Assert.That(Const("RADAR_OPACITY")).IsEqualTo(RadarRecord.Opacity);
        await Assert.That(Const("RADAR_ORIGINS")).IsEqualTo(RadarRecord.Origins);
        await Assert.That(Const("RADAR_EXTENT")).IsEqualTo(RadarRecord.Extent);
        await Assert.That(Const("RADAR_CENTRE_Y")).IsEqualTo(RadarRecord.CentreY);
        await Assert.That(Const("RADAR_MAX_PARTS")).IsEqualTo(RadarRecord.MaxParts);
        await Assert.That(Offset("a_rect")).IsEqualTo(RadarRecord.X0);
        await Assert.That(Offset("a_geo")).IsEqualTo(QuadRecord.X);
        await Assert.That(Offset("a_px")).IsEqualTo(QuadRecord.OffsetX);
        await Assert.That(Offset("a_rot")).IsEqualTo(QuadRecord.Rotation);
        await Assert.That(Offset("a_uv")).IsEqualTo(QuadRecord.U0);
        await Assert.That(Offset("a_seg")).IsEqualTo(LineRecord.X0);
        await Assert.That(Offset("a_len")).IsEqualTo(LineRecord.Length);
        await Assert.That(Offset("a_style")).IsEqualTo(LineRecord.Width);
        await Assert.That(Offset("a_pos")).IsEqualTo(TriangleVertex.X);
        var colors = Regex.Matches(js, @"\['a_color', 4, UNSIGNED_BYTE, true, (\d+)\]").Select(m => int.Parse(m.Groups[1].Value)).ToArray();
        await Assert.That(colors).IsEquivalentTo([QuadRecord.Color, LineRecord.Color, TriangleVertex.Color], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Sprite_Spec_Stride_And_Shapes_Match_The_Atlas_Module()
    {
        var js = ReadJs("glAtlas.js");

        await Assert.That(Regex.Match(js, @"SPRITE_STRIDE = (\d+)").Groups[1].Value).IsEqualTo(SpriteSpec.Stride.ToString());
        await Assert.That(Regex.Match(js, @"SPRITE_LAYOUT_HEADER = (\d+)").Groups[1].Value)
            .IsEqualTo(SpriteAtlas.LayoutHeader.ToString());
        await Assert.That(Regex.Match(js, @"PADDING = (\d+)").Groups[1].Value).IsEqualTo(ShelfPacker.Padding.ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_CIRCLE = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.Circle).ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_CHEVRON = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.Chevron).ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_RADAR_TARGET = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.RadarTarget).ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_BEACON = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.Beacon).ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_SART_BEACON = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.SartBeacon).ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_MOB_BEACON = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.MobBeacon).ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_EPIRB_BEACON = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.EpirbBeacon).ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_CROSS = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.Cross).ToString());
        await Assert.That(Regex.Match(js, @"SHAPE_OWN_RING = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteShape.OwnRing).ToString());
        await Assert.That(Regex.Match(js, @"VARIANT_OWN = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteVariant.Own).ToString());
        await Assert.That(Regex.Match(js, @"CATEGORY_SAIL = (\d+)").Groups[1].Value).IsEqualTo(((int)ShipCategory.Sail).ToString());
        await Assert.That(Regex.Match(js, @"CATEGORY_FISH = (\d+)").Groups[1].Value).IsEqualTo(((int)ShipCategory.Fish).ToString());
        await Assert.That(Regex.Match(js, @"CATEGORY_COMMERCIAL = (\d+)").Groups[1].Value).IsEqualTo(((int)ShipCategory.Commercial).ToString());
        await Assert.That(Regex.Match(js, @"CATEGORY_SERVICE = (\d+)").Groups[1].Value).IsEqualTo(((int)ShipCategory.Service).ToString());
    }

    // Which figures are whole on a chart is judged by these boxes. What the
    // module draws is pinned in its node test.
    [Test]
    public async Task The_Boxes_Of_The_Chart_Symbols_Hold_What_Is_Drawn()
    {
        var js = RepoFiles.Read("OnaPlotter", "wwwroot", "js", "__tests__", "glChartSprites.test.mjs");
        var table = Regex.Match(js, @"const EXTENTS = \{(.*?)\};", RegexOptions.Singleline).Groups[1].Value;
        var drawn = Regex.Matches(table, @"'?(\d+w?)'?: \[([^\]]*)\]").ToDictionary(
            m => m.Groups[1].Value,
            m => m.Groups[2].Value.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray());

        async Task Holds(PxBox box, string key)
        {
            float[] extent = drawn[key];
            await Assert.That(box.Left <= extent[0] && box.Top <= extent[1] && box.Right >= extent[2] && box.Bottom >= extent[3])
                .IsTrue().Because($"{key}: {box} holds {string.Join(' ', extent)}");
        }

        foreach (var shape in Enum.GetValues<S57Shape>())
        {
            if (shape != S57Shape.AreaDepth)
                await Holds(S57MarkLooks.HitBox(shape), $"{S57MarkLooks.FirstShape + (int)shape}");
            if (!S57Symbol.Of(shape).IsHazard) continue;
            foreach (bool wide in new[] { false, true })
            {
                var sprite = S57MarkLooks.Ring(shape, wide, ChartThemeKind.Light).Shape;
                await Holds(S57MarkLooks.RingBox(shape, wide), $"{(int)sprite}{(wide ? "w" : "")}");
            }
        }
    }

    [Test]
    public async Task The_Mark_Shapes_Match_The_Mark_Sprites_Module_And_It_Draws_Every_One()
    {
        // AtonNorth -> SHAPE_ATON_NORTH, PoiDrinkingWater -> SHAPE_POI_DRINKING_WATER.
        var js = ReadJs("glMarkSprites.js");
        var marks = Enum.GetValues<SpriteShape>().Where(s => s >= SpriteShape.AtonNorth && s <= SpriteShape.PoiPumpOut).ToArray();
        foreach (var shape in marks)
        {
            string name = "SHAPE_" + Regex.Replace(shape.ToString(), "(?<=[a-z])(?=[A-Z])", "_").ToUpperInvariant();
            await Assert.That(Regex.Match(js, name + @" = (\d+);").Groups[1].Value).IsEqualTo(((int)shape).ToString())
                .Because(name);
        }
        // isMarkSprite's range is exactly these.
        await Assert.That(marks.First()).IsEqualTo(SpriteShape.AtonNorth);
        await Assert.That(js).Contains("shape >= SHAPE_ATON_NORTH && shape <= SHAPE_POI_PUMP_OUT");
        await Assert.That(marks.Last()).IsEqualTo(SpriteShape.PoiPumpOut);
        await Assert.That(marks.Length).IsEqualTo(SpriteShape.PoiPumpOut - SpriteShape.AtonNorth + 1);
        await Assert.That(Regex.Match(js, @"VARIANT_VIRTUAL = (\d+)").Groups[1].Value).IsEqualTo(((int)SpriteVariant.Virtual).ToString());
    }

    [Test]
    public async Task The_Crows_Nest_Shapes_Match_Their_Module_And_The_Types()
    {
        var js = ReadJs("glCrowsNestSprites.js");
        var types = Enum.GetValues<CrowsNestType>();
        foreach (var type in types)
        {
            var shape = CrowsNestLayer.ShapeOf(type);
            await Assert.That(shape.ToString()).IsEqualTo("CrowsNest" + type);
            string name = "SHAPE_" + Regex.Replace(shape.ToString(), "(?<=[a-z])(?=[A-Z])", "_").ToUpperInvariant();
            await Assert.That(Regex.Match(js, name + @" = (\d+);").Groups[1].Value).IsEqualTo(((int)shape).ToString())
                .Because(name);
        }
        await Assert.That(Regex.Matches(js, @"export const SHAPE_CROWS_NEST_").Count).IsEqualTo(types.Length);
        await Assert.That(js).Contains("shape >= SHAPE_CROWS_NEST_MARINA && shape <= SHAPE_CROWS_NEST_OTHER");
    }

    [Test]
    public async Task The_Annotation_Shapes_Match_The_Annotation_Sprites_Module()
    {
        var js = ReadJs("glAnnotationSprites.js");
        var shapes = Enum.GetValues<SpriteShape>().Where(s => s >= SpriteShape.NotePin && s <= SpriteShape.SearchPin).ToArray();
        await Assert.That(shapes).IsEquivalentTo([SpriteShape.NotePin, SpriteShape.RegionHazard, SpriteShape.SearchPin]);
        foreach (var shape in shapes)
        {
            string name = "SHAPE_" + Regex.Replace(shape.ToString(), "(?<=[a-z])(?=[A-Z])", "_").ToUpperInvariant();
            await Assert.That(Regex.Match(js, name + @" = (\d+);").Groups[1].Value).IsEqualTo(((int)shape).ToString())
                .Because(name);
        }
    }

    [Test]
    public async Task The_Flows_Match_The_Flow_Sprites_Module()
    {
        var js = ReadJs("glFlowSprites.js");
        await Assert.That(js).Contains($"SHAPE_WIND_BARB_0 = {(int)SpriteShape.WindBarb0};");
        await Assert.That(js).Contains($"SHAPE_WIND_BARB_100 = {(int)SpriteShape.WindBarb100};");
        await Assert.That(js).Contains($"SHAPE_CURRENT_ARROW = {(int)SpriteShape.CurrentArrow};");
        await Assert.That(js).Contains($"SHAPE_CURRENT_SLACK = {(int)SpriteShape.CurrentSlack};");
        await Assert.That(js).Contains($"STAFF_FOOT = {WindBarbs.FootPx};");
    }

    [Test]
    public async Task The_Chart_Symbols_Match_The_Chart_Sprites_Module()
    {
        // ChartBuoyCan -> SHAPE_CHART_BUOY_CAN.
        var js = ReadJs("glChartSprites.js");
        var shapes = Enum.GetValues<SpriteShape>().Where(s => s >= SpriteShape.ChartIslet && s <= SpriteShape.ChartAreaDepth).ToArray();
        foreach (var shape in shapes)
        {
            string name = "SHAPE_" + Regex.Replace(shape.ToString(), "(?<=[a-z])(?=[A-Z])", "_").ToUpperInvariant();
            await Assert.That(Regex.Match(js, name + @" = (\d+);").Groups[1].Value).IsEqualTo(((int)shape).ToString())
                .Because(name);
        }
        // isChartSprite's range is exactly these.
        await Assert.That(shapes.Last()).IsEqualTo(SpriteShape.ChartAreaDepth);
        await Assert.That(shapes.Length).IsEqualTo(SpriteShape.ChartAreaDepth - SpriteShape.ChartIslet + 1);
        await Assert.That(js).Contains("shape >= SHAPE_CHART_ISLET && shape <= SHAPE_CHART_AREA_DEPTH");
        foreach (var pattern in Enum.GetValues<SpritePattern>())
        {
            string name = "PATTERN_" + Regex.Replace(pattern.ToString(), "(?<=[a-z])(?=[A-Z])", "_").ToUpperInvariant();
            await Assert.That(Regex.Match(js, name + @" = (\d+);").Groups[1].Value).IsEqualTo(((int)pattern).ToString())
                .Because(name);
        }
    }

    [Test]
    [Arguments(SceneSlot.BaseCharts, true)]
    [Arguments(SceneSlot.RainRadar, true)]
    [Arguments(SceneSlot.ChartOverlays, true)]
    [Arguments(SceneSlot.ChartMarks, false)]
    [Arguments(SceneSlot.RadarSweep, false)]
    [Arguments(SceneSlot.Labels, false)]
    public async Task Tile_Slots_Are_The_Chart_And_Rain_Radar_Slots(SceneSlot slot, bool tile)
    {
        await Assert.That(SceneBuffers.IsTileSlot(slot)).IsEqualTo(tile);
    }

    // --- Sprite atlas -------------------------------------------------------------------

    [Test]
    public async Task The_Atlas_Builds_When_Stale_And_Maps_Device_Rects_To_Uv_And_Css_Px()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        int circle = atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 14, 2, Rgba.White, Rgba.Black));
        await Assert.That(atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 14, 2, Rgba.White, Rgba.Black))).IsEqualTo(circle);

        await Assert.That(atlas.EnsureBuilt(bridge, 2, 0)).IsTrue();
        await Assert.That(atlas.EnsureBuilt(bridge, 2, 0)).IsFalse();

        var s = atlas.SpriteRect(circle);
        await Assert.That(s.WidthPx).IsEqualTo(18f);
        var layout = bridge.AtlasLayout;
        await Assert.That((s.U1, s.V1, s.HeightPx)).IsEqualTo(
            ((float)((layout[4] + 36) / layout[0]), (float)((layout[5] + 36) / layout[1]), 18f));
        await Assert.That(s.U1 - s.U0).IsEqualTo(36f / 256);
        await Assert.That(atlas.SpriteRect(1).IsEmpty).IsTrue();
        await Assert.That(atlas.SpriteRect(-1).IsEmpty).IsTrue();
        await Assert.That(bridge.AtlasSprites).IsEquivalentTo(new double[] { 0, 14, 2, Rgba.White.Packed, Rgba.Black.Packed, 0, 0, 0, 0, 0 }, CollectionOrdering.Matching);
        await Assert.That(atlas.Version).IsEqualTo(1L);
    }

    [Test]
    public async Task A_Chevron_Carries_Its_Variant_And_Ship_Category()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        var own = new SpriteSpec(SpriteShape.Chevron, 28, 0, Rgba.White, Rgba.White, SpriteVariant.Own);
        var fisher = own with { Variant = SpriteVariant.Target, Category = ShipCategory.Fish };

        int a = atlas.Sprite(own);
        int b = atlas.Sprite(fisher);
        atlas.EnsureBuilt(bridge, 1, 0);

        await Assert.That(a).IsNotEqualTo(b);
        await Assert.That(bridge.AtlasSprites.Skip(SpriteSpec.Stride).ToArray()).IsEquivalentTo(
            new double[] { 2, 28, 0, Rgba.White.Packed, Rgba.White.Packed, 0, (int)ShipCategory.Fish, 0, 0, 0 }, CollectionOrdering.Matching);
        await Assert.That(bridge.AtlasSprites[5]).IsEqualTo((double)SpriteVariant.Own);
    }

    private static SpriteSpec Dot(double sizePx, Rgba? fill = null) =>
        new(SpriteShape.Circle, sizePx, 1, fill ?? Rgba.White, Rgba.Black);

    [Test]
    public async Task A_New_Sprite_Joins_The_Others_And_A_Ratio_Change_Or_A_Restore_Builds_All()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        int first = atlas.Sprite(Dot(10));
        atlas.EnsureBuilt(bridge, 1, 0);
        var rect = atlas.SpriteRect(first);

        int second = atlas.Sprite(Dot(12));
        await Assert.That(atlas.NeedsBuild(0)).IsTrue();
        atlas.EnsureBuilt(bridge, 1, 0);
        await Assert.That((bridge.AtlasBuilds, bridge.AtlasAdditions)).IsEqualTo((1, 1));
        await Assert.That(atlas.SpriteRect(first)).IsEqualTo(rect);
        await Assert.That(atlas.SpriteRect(second).U0).IsEqualTo(15f / 256);

        await Assert.That(atlas.NeedsBuild(1)).IsTrue();
        atlas.EnsureBuilt(bridge, 2, 1);
        atlas.Invalidate();
        atlas.EnsureBuilt(bridge, 2, 1);

        await Assert.That((bridge.AtlasBuilds, bridge.AtlasAdditions)).IsEqualTo((3, 1));
        await Assert.That(bridge.AtlasSprites.Length).IsEqualTo(2 * SpriteSpec.Stride);
        await Assert.That(atlas.Version).IsEqualTo(4L);
    }

    [Test]
    public async Task A_Renderer_Without_A_Texture_Leaves_Every_Sprite_Out_Until_It_Draws_Them_Again()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        int first = atlas.Sprite(Dot(10));
        atlas.EnsureBuilt(bridge, 1, 0);

        // The browser took the context, and the frame running does not know yet.
        bridge.LoseContext();
        int second = atlas.Sprite(Dot(20));
        atlas.EnsureBuilt(bridge, 1, 0);
        await Assert.That((atlas.SpriteRect(first), atlas.SpriteRect(second))).IsEqualTo((default, default));

        bridge.RestoreContext();
        atlas.Invalidate();
        atlas.EnsureBuilt(bridge, 1, 0);
        await Assert.That(atlas.SpriteRect(first).IsEmpty || atlas.SpriteRect(second).IsEmpty).IsFalse();
    }

    [Test]
    public async Task A_Whole_Build_Leaves_Out_The_Sprites_Of_The_Old_Theme_Until_They_Are_Read_Again()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        var room = CappedPacking.On(atlas, 3);
        int day = atlas.Sprite(Dot(10));
        int plain = atlas.Sprite(Dot(20));
        atlas.EnsureBuilt(bridge, 1, 0);

        // The theme's own colour joins; the plain one is read again in the new version.
        atlas.ThemeChanged();
        int night = atlas.Sprite(Dot(10, Rgba.Black));
        atlas.EnsureBuilt(bridge, 1, 0);
        await Assert.That(atlas.SpriteRect(plain).IsEmpty).IsFalse();
        await Assert.That(atlas.Holds(day)).IsTrue();

        // The next one finds no room: the day colour goes for it.
        int late = atlas.Sprite(Dot(30));
        atlas.EnsureBuilt(bridge, 1, 0);
        await Assert.That(atlas.Holds(day)).IsFalse();
        foreach (int kept in new[] { plain, night, late }) await Assert.That(atlas.Holds(kept)).IsTrue();
        await Assert.That(atlas.NeedsBuild(0)).IsFalse();

        room.Capacity = 4;
        await Assert.That(atlas.Sprite(Dot(10))).IsEqualTo(day);
        await Assert.That(atlas.NeedsBuild(0)).IsTrue();
        atlas.EnsureBuilt(bridge, 1, 0);
        await Assert.That(atlas.SpriteRect(day).IsEmpty).IsFalse();
    }

    [Test]
    public async Task A_Build_After_A_Theme_Change_That_Holds_Every_Sprite_Is_Not_Repeated()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        atlas.Sprite(Dot(10));
        atlas.EnsureBuilt(bridge, 1, 0);

        atlas.ThemeChanged();
        atlas.Invalidate();
        atlas.EnsureBuilt(bridge, 1, 0);

        await Assert.That(atlas.NeedsBuild(0)).IsFalse();
    }

    // Sprites are kept in an array that starts with room for 32.
    [Test]
    public async Task A_Sprite_Never_Added_Has_No_Rect()
    {
        var atlas = new SpriteAtlas();
        for (int i = 0; i < 32; i++) atlas.Sprite(Dot(10 + i));

        await Assert.That(atlas.SpriteRect(32)).IsEqualTo(default);
    }

    [Test]
    public async Task A_Theme_Change_That_Overflows_The_Atlas_Keeps_The_Old_Sprites_For_The_One_Build_The_Layers_Need_To_Read_Them()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        CappedPacking.On(atlas, 2);
        int day = atlas.Sprite(Dot(10));
        int plain = atlas.Sprite(Dot(20));
        atlas.EnsureBuilt(bridge, 1, 0);

        atlas.ThemeChanged();
        int night = atlas.Sprite(Dot(10, Rgba.Black));
        atlas.EnsureBuilt(bridge, 1, 0);
        await Assert.That(atlas.SpriteRect(plain).IsEmpty).IsFalse();
        await Assert.That(atlas.SpriteRect(night).IsEmpty).IsTrue();

        await Assert.That(atlas.NeedsBuild(0)).IsTrue();
        atlas.EnsureBuilt(bridge, 1, 0);
        await Assert.That(atlas.Holds(day)).IsFalse();
        await Assert.That(atlas.Holds(plain) && atlas.Holds(night)).IsTrue();
        await Assert.That(atlas.NeedsBuild(0)).IsFalse();
    }

    [Test]
    public async Task A_Sprite_That_Does_Not_Fit_Is_Empty_And_Not_Built_Again()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge { MaxAtlasSizePx = 8 };
        int s = atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 10, 1, Rgba.White, Rgba.White));

        atlas.EnsureBuilt(bridge, 1, 0);

        await Assert.That(atlas.SpriteRect(s).IsEmpty).IsTrue();
        await Assert.That(atlas.NeedsBuild(0)).IsFalse();
    }

    [Test]
    public async Task A_Build_That_Throws_Stays_Stale_And_Keeps_The_Old_Rects()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        int a = atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 10, 1, Rgba.White, Rgba.White));
        atlas.EnsureBuilt(bridge, 1, 0);
        var before = atlas.SpriteRect(a);
        long version = atlas.Version;
        int b = atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 12, 1, Rgba.White, Rgba.White));
        bridge.ThrowOnBuildAtlas = true;

        await Assert.That(() => atlas.EnsureBuilt(bridge, 1, 0)).Throws<InvalidOperationException>();

        await Assert.That(atlas.NeedsBuild(0)).IsTrue();
        await Assert.That(atlas.Version).IsEqualTo(version);
        bridge.ThrowOnBuildAtlas = false;
        await Assert.That(atlas.EnsureBuilt(bridge, 1, 0)).IsTrue();
        await Assert.That(atlas.SpriteRect(a)).IsEqualTo(before);
        // Beside the first: the failed build took none of the free room.
        await Assert.That(atlas.SpriteRect(b).IsEmpty).IsFalse();
        await Assert.That(bridge.AtlasLayout.Skip(SpriteAtlas.LayoutHeader).ToArray())
            .IsEquivalentTo(new double[] { 15, 1, 15, 15 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Rebuild_For_A_Restored_Context_That_Throws_Is_Tried_Again()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        atlas.Sprite(Dot(10));
        atlas.EnsureBuilt(bridge, 1, 0);
        atlas.Invalidate();
        bridge.ThrowOnBuildAtlas = true;
        await Assert.That(() => atlas.EnsureBuilt(bridge, 1, 0)).Throws<InvalidOperationException>();
        bridge.ThrowOnBuildAtlas = false;

        await Assert.That(atlas.EnsureBuilt(bridge, 1, 0)).IsTrue();

        await Assert.That(bridge.AtlasBuilds).IsEqualTo(2);
    }

    [Test]
    public async Task Rects_Follow_The_Last_Build_Not_A_Sprite_Added_Since()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();
        int first = atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 10, 1, Rgba.White, Rgba.White));
        atlas.EnsureBuilt(bridge, 1, 0);
        var rect = atlas.SpriteRect(first);

        // A sprite added after the build shifts nothing until the next one.
        int late = atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 14, 1, Rgba.White, Rgba.White));

        await Assert.That(atlas.SpriteRect(late).IsEmpty).IsTrue();
        await Assert.That(atlas.SpriteRect(first)).IsEqualTo(rect);
        await Assert.That(rect.IsEmpty).IsFalse();
    }

    [Test]
    public async Task No_Sprite_Builds_Nothing_In_The_Renderer()
    {
        var atlas = new SpriteAtlas();
        var bridge = new FakeGlBridge();

        await Assert.That(atlas.EnsureBuilt(bridge, 1, 0)).IsTrue();

        await Assert.That(bridge.AtlasBuilds).IsEqualTo(0);
        await Assert.That(atlas.NeedsBuild(0)).IsFalse();
        await Assert.That(atlas.SpriteCount).IsEqualTo(0);
    }

    // --- Camera fit
    // ----------------------------------------------------------------------

    [Test]
    public async Task Fit_Snaps_Down_To_The_Step_And_Centres_The_Box()
    {
        var cam = new MapCamera(1024, 768, maxZoom: 19);
        var min = new WorldPoint(0.5, 0.5);
        var max = new WorldPoint(0.501, 0.501);

        var (center, zoom) = CameraFit.Fit(cam, min, max, 40, 1);

        // min(944, 688) / 0.001 = 688 000 px per world; log2(688000 / 256) = 11.39.
        await Assert.That(zoom).IsEqualTo(11.0);
        await Assert.That(center).IsEqualTo(new WorldPoint(0.5005, 0.5005));
        await Assert.That(CameraFit.Fit(cam, min, max, 40, 0.5).Zoom).IsEqualTo(11.0);
        await Assert.That(CameraFit.Fit(cam, min, max, 40, 0).Zoom).IsEqualTo(Math.Log2(688000 / 256.0)).Within(1e-9);
    }

    [Test]
    [Arguments(30.0, 0, 0, 0, 0)]
    [Arguments(90.0, 0, 0, 0, 0)]
    [Arguments(200.0, 0, 0, 0, 0)]
    [Arguments(0.0, 300, 100, 20, 0)]
    [Arguments(90.0, 300, 100, 20, 0)]
    [Arguments(333.0, 0, 50, 400, 200)]
    [Arguments(0.0, 0, 0, 0, 500)]
    public async Task Fit_On_A_Turned_Camera_Keeps_Every_Corner_Inside_The_Padding_Of_The_Free_Part(
        double bearing, double left, double top, double right, double bottom)
    {
        var cam = new MapCamera(1024, 768, maxZoom: 24);
        var min = new WorldPoint(0.5, 0.5);
        var max = new WorldPoint(0.503, 0.501);

        var (center, zoom) = CameraFit.Fit(cam, min, max, 40, 0, bearing, insets: new FitInsets(left, top, right, bottom));
        cam.JumpTo(center, zoom, bearing);

        double maxX = 0, maxY = 0;
        foreach (var corner in new[] { min, max, new WorldPoint(min.X, max.Y), new WorldPoint(max.X, min.Y) })
        {
            var p = cam.WorldToScreen(corner);
            await Assert.That(p.X).IsGreaterThanOrEqualTo(left + 40 - 1e-6);
            await Assert.That(p.X).IsLessThanOrEqualTo(1024 - right - 40 + 1e-6);
            await Assert.That(p.Y).IsGreaterThanOrEqualTo(top + 40 - 1e-6);
            await Assert.That(p.Y).IsLessThanOrEqualTo(768 - bottom - 40 + 1e-6);
            maxX = Math.Max(maxX, Math.Abs(p.X - (left + 1024 - right) / 2));
            maxY = Math.Max(maxY, Math.Abs(p.Y - (top + 768 - bottom) / 2));
        }
        // Unsnapped, it touches the padding on one axis: the tightest fit.
        await Assert.That(Math.Max(maxX / ((1024 - left - right) / 2 - 40), maxY / ((768 - top - bottom) / 2 - 40))).IsEqualTo(1.0).Within(1e-9);
        // North up is the north-up fit.
        await Assert.That(CameraFit.Fit(cam, min, max, 40, 0, 0)).IsEqualTo(CameraFit.Fit(cam, min, max, 40, 0));
    }

    [Test]
    public async Task Fit_Rounds_Float_Noise_To_A_Hundredth_Of_The_Step_First()
    {
        var cam = new MapCamera(256 + 80, 256 + 80, maxZoom: 19);
        // A box that fits exactly at zoom 3, but a hair wider.
        double size = 1.0 / 8 * (1 + 1e-9);

        var (_, zoom) = CameraFit.Fit(cam, new WorldPoint(0, 0), new WorldPoint(size, size), 40, 1);

        await Assert.That(zoom).IsEqualTo(3.0);
    }

    [Test]
    public async Task Fit_Of_A_Point_Goes_To_The_Max_And_A_Tiny_Viewport_To_The_Min()
    {
        var cam = new MapCamera(1024, 768, minZoom: 2, maxZoom: 19);
        var p = new WorldPoint(0.3, 0.4);

        await Assert.That(CameraFit.Fit(cam, p, p, 40, 1)).IsEqualTo((p, 19.0));
        await Assert.That(CameraFit.Fit(cam, p, p, 40, 1, maxZoom: 14).Zoom).IsEqualTo(14.0);
        var small = new MapCamera(60, 60, minZoom: 2, maxZoom: 19);
        await Assert.That(CameraFit.Fit(small, p, new WorldPoint(0.4, 0.5), 40, 1).Zoom).IsEqualTo(2.0);
        await Assert.That(CameraFit.Fit(cam, new WorldPoint(0.4, 0.5), p, 40, 1).Center).IsEqualTo(new WorldPoint(0.35, 0.45));
    }

    // --- Polylines ------------------------------------------------------------------------

    [Test]
    public async Task Line_Records_Carry_Segments_Relative_To_The_Origin_With_Running_Length()
    {
        WorldPoint[] world = [new(1, 1), new(1.003, 1.004), new(1.003, 1.010)];
        var dest = new float[2 * LineRecord.Floats];

        int n = Polylines.WriteRecords(world, new WorldPoint(1, 1), 3.5f, 4, 4, Rgba.Black, dest);

        await Assert.That(n).IsEqualTo(2);
        await Assert.That(dest[LineRecord.X1]).IsEqualTo((float)(1.003 - 1));
        await Assert.That(dest[LineRecord.Length]).IsEqualTo(0f);
        await Assert.That((double)dest[LineRecord.Floats + LineRecord.Length]).IsEqualTo(0.005).Within(1e-9);
        await Assert.That(dest[LineRecord.Floats + LineRecord.Dash]).IsEqualTo(4f);
        await Assert.That(Polylines.WriteRecords([new(1, 1)], default, 1, 0, 0, Rgba.Black, dest)).IsEqualTo(0);
        await Assert.That(Polylines.WriteRecords([], default, 1, 0, 0, Rgba.Black, dest)).IsEqualTo(0);
        // One float short of the two records: refused before a record is written.
        var tooShort = new float[2 * LineRecord.Floats - 1];
        await Assert.That(() => Polylines.WriteRecords(world, default, 1, 0, 0, Rgba.Black, tooShort)).Throws<ArgumentException>();
        await Assert.That(tooShort.All(v => v == 0)).IsTrue();
    }

    [Test]
    public async Task Continue_Keeps_A_Line_Across_The_Antimeridian()
    {
        // Lon 179.9 then -179.9: one step east, not most of the world west.
        double a = Projection.ToWorld(0, 179.9).X;
        double b = WorldWrap.Continue(Projection.ToWorld(0, -179.9).X, a);

        await Assert.That(b - a).IsEqualTo(0.2 / 360).Within(1e-12);
        var (min, max) = Polylines.Bounds([new(a, 0.5), new(b, 0.4)]);
        await Assert.That(min).IsEqualTo(new WorldPoint(a, 0.4));
        await Assert.That(max).IsEqualTo(new WorldPoint(b, 0.5));
    }
}
