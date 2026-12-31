using TUnit.Assertions.Enums;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine.Layers.Regions;

/// <summary>
/// The rest of <see cref="NotesRegionsLayer"/>: <see cref="NoteLayer"/>,
/// <see cref="CirclePreviewLayer"/> and <see cref="SearchPinLayer"/>.
/// </summary>
public class NotesAndPinsTests
{
    private static void Note(AnnotationRig rig, string id, double x, double y, string? title = "T", string? text = null)
    {
        var at = rig.At(x, y);
        rig.Notes.Add(id, at[0], at[1], title, text, null);
    }

    [Test]
    public async Task Without_Popups_A_Region_Asked_For_Is_Shown_And_A_Note_Asks_For_Nothing()
    {
        var rig = new AnnotationRig();
        Note(rig, "n1", 400, 300);
        rig.Add("r1", rig.Box(3000, 2000, 200, 100));
        rig.Bridge.Settle();

        rig.Layer.OpenNotePopup("n1");
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Layer.FocusRegion("r1", default);
        rig.Bridge.Settle();
        await Assert.That(rig.RegionAt(512, 384)).IsEqualTo("r1");
    }

    // --- Notes ---------------------------------------------------------------------------------

    [Test]
    public async Task A_Note_Is_A_Pin_In_The_Themes_Colours_Standing_On_Its_Position()
    {
        var rig = new AnnotationRig();
        Note(rig, "n1", 400, 300);
        rig.Bridge.Settle();

        var batch = rig.Notes.Set.Batch;
        var at = rig.QuadPoints(batch).Single();
        await Assert.That(at.X).IsEqualTo(400).Within(0.01);
        await Assert.That(at.Y).IsEqualTo(300).Within(0.01);
        // The sprite's centre is lifted by half its height.
        var quad = rig.Records(batch);
        await Assert.That(quad[QuadRecord.OffsetY] + quad[QuadRecord.OffsetH] / 2).IsEqualTo(-NoteLayer.LiftPx).Within(1e-3f);
        await Assert.That(rig.Sprite(batch)).IsEqualTo((SpriteShape.NotePin, AnnotationRig.NoteFill, AnnotationRig.NoteStroke));

        // Taken on the pin, not under its tip.
        await Assert.That(rig.Notes.TryResolveHit(rig.Hit(400, 280), out var note)).IsTrue();
        await Assert.That(note.Id).IsEqualTo("n1");
        await Assert.That(rig.Hit(400, 274).IsHit).IsTrue();
        await Assert.That(rig.Hit(400, 306).IsHit).IsFalse();
        // No name on the chart.
        await Assert.That(rig.Host.Labels!.Placed.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Notes_Redrawn_Unchanged_Keep_Key_And_Popup_And_Upload_Nothing()
    {
        var rig = new AnnotationRig();
        const int n = 60;
        var ids = Enumerable.Range(0, n).Select(i => "n" + i).ToArray();
        var at = Enumerable.Range(0, n).Select(i => rig.At(20 + i % 12 * 80, 60 + i / 12 * 100)).ToArray();
        void AddAll()
        {
            for (int i = 0; i < n; i++) rig.Notes.Add(ids[i], at[i][0], at[i][1], "T", "D", "2026-01-01T00:00:00Z");
        }
        AddAll();
        rig.Bridge.Settle();
        await Assert.That(rig.Notes.TryGetKey("n5", out long key)).IsTrue();
        rig.Notes.TryGetShown(key, out var popup, out _);

        rig.Bridge.ClearLog();
        AddAll();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        foreach (var id in ids) rig.Notes.Remove(id);
        AddAll();
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Log.Where(l => l.StartsWith("upload") || l.StartsWith("remove"))).IsEmpty();

        await Assert.That(rig.Notes.TryGetKey("n5", out long again)).IsTrue();
        await Assert.That(again).IsEqualTo(key);
        rig.Notes.TryGetShown(key, out var now, out _);
        await Assert.That(ReferenceEquals(now, popup)).IsTrue();
    }

    [Test]
    public async Task A_Changed_Note_Is_Taken_In_Place_And_A_Removed_One_Leaves()
    {
        var rig = new AnnotationRig();
        Note(rig, "a", 300, 300);
        Note(rig, "b", 500, 300);
        rig.Bridge.Settle();
        rig.Notes.TryGetKey("a", out long key);

        rig.Notes.Remove("a");
        Note(rig, "a", 350, 320, "New", "Text");
        rig.Notes.Remove("b");
        rig.Notes.Remove("never");
        rig.Bridge.Settle();

        var at = rig.QuadPoints(rig.Notes.Set.Batch).Single();
        await Assert.That(at.X).IsEqualTo(350).Within(0.01);
        await Assert.That(rig.Notes.TryGetShown(key, out var note, out _)).IsTrue();
        await Assert.That((note.Title, note.Description)).IsEqualTo(("New", "Text"));
        await Assert.That(rig.Notes.TryGetKey("b", out _)).IsFalse();

        rig.Notes.Remove("a");
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Notes.Set.Batch)).IsFalse();
    }

    [Test]
    public async Task A_Note_Without_A_Position_Is_Reported_And_Not_Drawn()
    {
        var rig = new AnnotationRig();
        rig.Notes.Add("bad", double.NaN, 10, "T", null, null);
        rig.Bridge.Settle();
        await Assert.That(rig.Notes.TryGetKey("bad", out _)).IsFalse();
        await Assert.That(rig.Warnings.Single()).Contains("bad");

        // The page's next redraw says nothing new, until it was good again.
        rig.Notes.Add("bad", double.NaN, 10, "T", null, null);
        await Assert.That(rig.Warnings.Length).IsEqualTo(1);
        Note(rig, "bad", 400, 300);
        rig.Notes.Remove("bad");
        rig.Notes.Add("bad", double.NaN, 10, "T", null, null);
        await Assert.That(rig.Warnings.Length).IsEqualTo(2);
    }

    [Test]
    public async Task A_Removed_Note_Has_No_Popup_At_Once_And_Is_A_New_One_When_Added_After_It_Left()
    {
        var rig = new AnnotationRig();
        Note(rig, "n", 400, 300);
        rig.Bridge.Settle();
        var hit = rig.Hit(400, 285);
        rig.Notes.TryGetKey("n", out long key);

        rig.Notes.Remove("n");
        await Assert.That(rig.Notes.TryResolveHit(hit, out _)).IsFalse();
        await Assert.That(rig.Notes.TryGetShown(key, out _, out _)).IsFalse();
        await Assert.That(rig.Notes.TryGetKey("n", out _)).IsFalse();
        rig.Bridge.Settle();
        Note(rig, "n", 400, 300);
        rig.Bridge.Settle();
        await Assert.That(rig.Notes.TryGetShown(key, out _, out _)).IsFalse();
        await Assert.That(rig.Notes.TryResolveHit(rig.Hit(400, 285), out _)).IsTrue();
    }

    [Test]
    public async Task A_Theme_Change_Recolours_The_Pins()
    {
        var rig = new AnnotationRig();
        Note(rig, "n1", 400, 300);
        rig.Bridge.Settle();
        var night = new Rgba(80, 30, 10, 255);
        rig.Bridge.Colors[NoteLayer.FillToken] = night.Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();
        await Assert.That(rig.Sprite(rig.Notes.Set.Batch).Fill).IsEqualTo(night);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task Notes_Are_Under_The_Hazard_Glyphs_And_Those_Under_The_Search_Pin()
    {
        var rig = new AnnotationRig(reducedMotion: true);
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        rig.Add("r", rig.Box(300, 200, 200, 100), hazard: true);
        Note(rig, "n", 500, 300);
        rig.Bridge.Settle();

        int[] stack = [rig.Notes.Set.Batch.Value, rig.Regions.Glyphs.Value, rig.Layer.SearchPin.Batch.Value];
        await Assert.That(rig.Bridge.DrawOrder.Where(stack.Contains)).IsEquivalentTo(stack, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_New_Palette_The_Atlas_Is_Too_Full_For_Leaves_The_Pins_In_The_Old_One_For_A_Frame()
    {
        var rig = new AnnotationRig();
        Note(rig, "n", 500, 300);
        // A sprite of the old theme that nothing asks for in the new one.
        rig.Host.Atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 40, 0, AnnotationRig.NoteFill, Rgba.Transparent));
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        rig.FillSpriteAtlas();
        rig.Bridge.Colors[NoteLayer.FillToken] = new Rgba(80, 30, 10, 255).Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Frame();
        await Assert.That(rig.Sprite(rig.Notes.Set.Batch).Fill).IsEqualTo(AnnotationRig.NoteFill);

        // Without the old palette's sprites there is room.
        rig.Bridge.Settle();
        await Assert.That(rig.Sprite(rig.Notes.Set.Batch).Fill).IsEqualTo(new Rgba(80, 30, 10, 255));
        await Assert.That(rig.Notes.TryResolveHit(rig.Hit(500, 290), out var note)).IsTrue();
        await Assert.That(note.Id).IsEqualTo("n");
    }

    // --- The circle preview --------------------------------------------------------------------

    [Test]
    public async Task The_Circle_Preview_Is_Dashed_Over_The_Regions_At_Its_Radius_And_Takes_No_Tap()
    {
        var rig = new AnnotationRig();
        var c = rig.At(500, 400);
        rig.Layer.Preview.Set(c[0], c[1], 300);
        rig.Bridge.Settle();
        // A region added later still draws under it.
        rig.Add("r", rig.Box(100, 100, 50, 50));
        rig.Bridge.Settle();

        var circle = rig.Layer.Preview.Circle;
        double r = CircleFigure.RadiusWorld(300, c[0]) * rig.Host.Camera.Scale;
        foreach (var p in rig.Corners(circle.Edge))
            await Assert.That(double.Hypot(p.X - 500, p.Y - 400)).IsEqualTo(r).Within(0.05);
        var edge = rig.Records(circle.Edge);
        await Assert.That((edge[LineRecord.Width], edge[LineRecord.Dash], edge[LineRecord.Gap])).IsEqualTo((1.6f, 4f, 4f));
        await Assert.That(rig.Color(circle.Edge, LineRecord.Color)).IsEqualTo(AnnotationRig.PreviewColor);
        await Assert.That(rig.Color(circle.Fill, TriangleVertex.Color)).IsEqualTo(AnnotationRig.PreviewColor.WithOpacity(0.12));
        var order = rig.Bridge.DrawOrder;
        await Assert.That(Array.IndexOf(order, circle.Fill.Value))
            .IsGreaterThan(Array.IndexOf(order, rig.Regions.Batches("r").Edge.Value));
        await Assert.That(rig.Hit(500, 400).IsHit).IsFalse();
    }

    [Test]
    public async Task The_Circle_Preview_Follows_Its_Inputs_And_Bad_Ones_Show_Nothing()
    {
        var rig = new AnnotationRig();
        var preview = rig.Layer.Preview;
        var c = rig.At(500, 400);
        foreach (var (lat, lon, radius) in new[]
        {
            (c[0], c[1], 0d), (c[0], c[1], -5), (c[0], c[1], double.NaN), (double.NaN, c[1], 100), (c[0], double.PositiveInfinity, 100),
        })
        {
            preview.Set(c[0], c[1], 300);
            rig.Bridge.Settle();
            await Assert.That(rig.Has(preview.Circle.Edge)).IsTrue();
            preview.Set(lat, lon, radius);
            rig.Bridge.Settle();
            await Assert.That(rig.Has(preview.Circle.Edge) || rig.Has(preview.Circle.Fill)).IsFalse();
        }

        preview.Set(c[0], c[1], 300);
        rig.Bridge.Settle();
        preview.Set(c[0], c[1], 300);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        // From a small circle to one of more chords, and to another place.
        preview.Set(c[0], c[1], 30);
        rig.Bridge.Settle();
        var to = rig.At(300, 300);
        preview.Set(to[0], to[1], 400);
        rig.Bridge.Settle();
        double r = CircleFigure.RadiusWorld(400, to[0]) * rig.Host.Camera.Scale;
        foreach (var p in rig.Corners(preview.Circle.Edge))
            await Assert.That(double.Hypot(p.X - 300, p.Y - 300)).IsEqualTo(r).Within(0.05);
        preview.Clear();
        rig.Bridge.Settle();
        await Assert.That(rig.Has(preview.Circle.Edge)).IsFalse();
    }

    [Test]
    public async Task A_Theme_Change_Recolours_The_Circle_Preview()
    {
        var rig = new AnnotationRig();
        rig.Layer.SetCirclePreview(AnnotationRig.Lat, AnnotationRig.Lon, 200);
        rig.Bridge.Settle();
        var night = new Rgba(80, 30, 10, 255);
        rig.Bridge.Colors[CirclePreviewLayer.ColorToken] = night.Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();
        await Assert.That(rig.Color(rig.Layer.Preview.Circle.Edge, LineRecord.Color)).IsEqualTo(night);
        await Assert.That(rig.Color(rig.Layer.Preview.Circle.Fill, TriangleVertex.Color)).IsEqualTo(night.WithOpacity(0.12));
    }

    // --- The search pin ------------------------------------------------------------------------

    private static double Width(AnnotationRig rig) => rig.Records(rig.Layer.SearchPin.Batch)[QuadRecord.OffsetW];

    [Test]
    public async Task Reduced_Motion_Ends_The_Search_Pins_Pulse_For_Good()
    {
        var rig = new AnnotationRig();
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        rig.Bridge.Frame();
        double still = Width(rig);
        rig.Bridge.WakeFrame(SearchPinLayer.PulseMs / 2 - GlEngineHost.PulseIntervalMs);

        rig.Bridge.ChangeReducedMotion(true);
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.SearchPin.IsPulsing).IsFalse();
        await Assert.That(Width(rig)).IsEqualTo(still).Within(1e-6);

        rig.Bridge.ChangeReducedMotion(false);
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.SearchPin.IsPulsing).IsFalse();
    }

    [Test]
    public async Task The_Search_Pin_Pulses_Six_Times_Then_Rests()
    {
        var rig = new AnnotationRig();
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        var pin = rig.Layer.SearchPin;
        rig.Bridge.Frame();
        double still = Width(rig), tall = rig.Records(pin.Batch)[QuadRecord.OffsetH], start = rig.Bridge.Clock;
        await Assert.That(rig.Sprite(pin.Batch).Shape).IsEqualTo(SpriteShape.SearchPin);
        await Assert.That(rig.Bridge.Batches[pin.Batch.Value].Slot).IsEqualTo(SceneSlot.Icons);

        // It swells and fades together.
        rig.Bridge.WakeFrame(SearchPinLayer.PulseMs / 4 - GlEngineHost.PulseIntervalMs);
        double pulse = (Width(rig) / still - 1) / 0.15;
        await Assert.That(pulse).IsBetween(0.1, 0.9);
        await Assert.That((double)rig.Color(pin.Batch, QuadRecord.Color).A).IsEqualTo(255 * (1 - 0.2 * pulse)).Within(1);
        rig.Bridge.WakeFrame(SearchPinLayer.PulseMs / 4 - GlEngineHost.PulseIntervalMs);
        await Assert.That(Width(rig) / still).IsEqualTo(1.15).Within(1e-5);
        await Assert.That(rig.Records(pin.Batch)[QuadRecord.OffsetH] / tall).IsEqualTo(1.15).Within(1e-5);
        await Assert.That(rig.Color(pin.Batch, QuadRecord.Color)).IsEqualTo(Rgba.White.WithOpacity(0.8));
        rig.Bridge.WakeFrame(SearchPinLayer.PulseMs / 2 - GlEngineHost.PulseIntervalMs);
        await Assert.That(Width(rig)).IsEqualTo(still).Within(1e-5);

        rig.Bridge.WakeFrame(start + SearchPinLayer.Pulses * SearchPinLayer.PulseMs - 1 - rig.Bridge.WakeDueAt!.Value);
        await Assert.That(pin.IsPulsing).IsTrue();
        rig.Bridge.WakeFrame();
        await Assert.That(pin.IsPulsing).IsFalse();
        await Assert.That(rig.Bridge.WakeDueAt).IsNull();
        await Assert.That(Width(rig)).IsEqualTo(still).Within(1e-6);
        await Assert.That(rig.Color(pin.Batch, QuadRecord.Color)).IsEqualTo(Rgba.White);
        // It takes no pointer.
        await Assert.That(rig.Hit(512, 384).IsHit).IsFalse();

        rig.View.ClearSearchPin();
        rig.Bridge.Settle();
        await Assert.That(rig.Has(pin.Batch)).IsFalse();
    }

    [Test]
    public async Task A_Second_Search_Pick_Moves_The_Pin_And_Pulses_Anew()
    {
        var rig = new AnnotationRig();
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        rig.Bridge.Frame();
        await Assert.That(rig.Layer.SearchPin.IsPulsing).IsTrue();
        while (rig.Layer.SearchPin.IsPulsing) rig.Bridge.WakeFrame(200);

        rig.View.FlyToSearchResult(AnnotationRig.Lat + 0.01, AnnotationRig.Lon, 14);
        rig.Bridge.Frame();
        await Assert.That(rig.Layer.SearchPin.IsPulsing).IsTrue();
        while (rig.Layer.SearchPin.IsPulsing) rig.Bridge.WakeFrame(200);
        var at = rig.QuadPoints(rig.Layer.SearchPin.Batch).Single();
        await Assert.That(at.X).IsEqualTo(512).Within(0.5);
        await Assert.That(at.Y).IsEqualTo(384).Within(0.5);
    }

    [Test]
    public async Task The_Search_Pin_Is_Still_Under_Reduced_Motion()
    {
        var rig = new AnnotationRig(reducedMotion: true);
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Layer.SearchPin.Batch)).IsTrue();
        await Assert.That(rig.Layer.SearchPin.IsPulsing).IsFalse();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task The_Resting_Search_Pin_Follows_The_Theme_There_And_Back()
    {
        var rig = new AnnotationRig(reducedMotion: true);
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        rig.Bridge.Settle();
        var pin = rig.Layer.SearchPin.Batch;
        var day = rig.Sprite(pin).Stroke;

        // Back to day, whose picture the atlas still holds.
        foreach (var stroke in new[] { new Rgba(80, 30, 10, 255), day })
        {
            rig.Bridge.Colors[SearchPinLayer.StrokeToken] = stroke.Packed;
            rig.Host.Theme.Refresh();
            rig.Bridge.Settle();
            await Assert.That(rig.Sprite(pin).Stroke).IsEqualTo(stroke);
        }
    }

    [Test]
    public async Task The_Search_Pin_Stays_On_Its_Place_Across_The_Antimeridian()
    {
        var rig = new AnnotationRig(lon: 179.999, reducedMotion: true);
        rig.View.FlyToSearchResult(AnnotationRig.Lat, 179.999, 14);
        rig.Bridge.Settle();

        rig.Host.MoveCamera(static (cam, to) => cam.JumpTo(to), Projection.ToWorld(AnnotationRig.Lat, -179.999));
        rig.Bridge.Settle();

        var at = rig.QuadPoints(rig.Layer.SearchPin.Batch).Single();
        await Assert.That(at.X).IsBetween(0, 512);
    }

    [Test]
    public async Task A_Pulsing_Search_Pin_Off_The_Screen_Asks_For_No_Frames()
    {
        var rig = new AnnotationRig();
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Layer.SearchPin.IsPulsing).IsTrue();

        rig.Pan(3000, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Pan(-3000, 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);
    }

    [Test]
    public async Task The_Search_Pin_Takes_The_New_Palette_While_It_Stands()
    {
        var rig = new AnnotationRig(reducedMotion: true);
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        rig.Bridge.Settle();
        var accent = new Rgba(200, 60, 40, 255);
        await Assert.That(rig.Sprite(rig.Layer.SearchPin.Batch).Stroke).IsNotEqualTo(accent);

        rig.Bridge.Colors[SearchPinLayer.StrokeToken] = accent.Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();

        await Assert.That(rig.Sprite(rig.Layer.SearchPin.Batch).Stroke).IsEqualTo(accent);
    }

    [Test]
    public async Task A_Search_Pin_The_Atlas_Has_No_Room_For_Is_Drawn_Once_It_Has()
    {
        var rig = new AnnotationRig(reducedMotion: true);
        rig.Bridge.LoseContext();
        var room = CappedPacking.On(rig.Host.Atlas, 0);
        rig.Bridge.RestoreContext();
        rig.View.FlyToSearchResult(AnnotationRig.Lat, AnnotationRig.Lon, 14);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Layer.SearchPin.Batch)).IsFalse();

        rig.Bridge.LoseContext();
        room.Capacity = int.MaxValue;
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();
        await Assert.That(rig.Sprite(rig.Layer.SearchPin.Batch).Shape).IsEqualTo(SpriteShape.SearchPin);
    }
}
