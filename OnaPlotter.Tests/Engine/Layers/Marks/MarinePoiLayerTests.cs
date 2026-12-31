using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using static OnaPlotter.Tests.Engine.ScreenAssert;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Engine.Layers.Marks;

/// <summary>
/// <see cref="MarinePoiLayer"/> through <see cref="FakeGlBridge"/>: the OSM
/// marine points of interest on the chart. Hidden until a category is on,
/// every category has its symbol in its own box centred on the POI, the
/// same array pushed again costs nothing, names are the lowest
/// labels, and a tap names the POI.
/// </summary>
public class MarinePoiLayerTests
{
    private static readonly Dictionary<string, string> NoTags = [];

    private static MarinePoiPayload Poi(MarkRig rig, string id, double x, double y,
        MarinePoiCategory category = MarinePoiCategory.Marina, string? name = null)
    {
        var (lat, lon) = rig.At(x, y);
        return new MarinePoiPayload(id, category, lat, lon, name, NoTags);
    }

    [Test]
    public async Task Every_Category_Has_Its_Own_Symbol_In_Its_Own_Box()
    {
        var rig = new MarkRig();
        var categories = Enum.GetValues<MarinePoiCategory>();
        rig.Pois.SetMarinePoisVisible(true);
        rig.Bridge.Settle();
        long atlas = rig.Host.Atlas.Version;
        rig.Pois.SetMarinePois(categories.Select((c, i) => Poi(rig, "n" + i, 60 + i * 100, 300, c)).ToArray());
        rig.Bridge.Frame();
        // Every symbol was in the atlas before the first POI.
        await Assert.That(rig.Host.Atlas.Version).IsEqualTo(atlas);

        var sprites = rig.Sprites(rig.Pois.Set.Batch);
        var at = rig.QuadPoints(rig.Pois.Set.Batch);
        await Assert.That(sprites.Select(s => s.Shape).Distinct().Count()).IsEqualTo(categories.Length);
        for (int i = 0; i < categories.Length; i++)
        {
            await Assert.That(sprites[i].Shape).IsEqualTo(MarinePoiLayer.ShapeOf(categories[i]));
            await Assert.That(sprites[i].SizePx).IsEqualTo((double)MarinePoiLayer.SizeOf(categories[i]));
            // Drawn like a target, above the plain map symbols.
            await Assert.That(sprites[i].Variant).IsEqualTo(SpriteVariant.Target);
            // Centred on the POI, whatever its box.
            await IsAt(at[i], 60 + i * 100, 300);
        }
        // The SVGs' own sizes.
        await Assert.That(MarinePoiLayer.SizeOf(MarinePoiCategory.Fuel)).IsEqualTo(28f);
        await Assert.That(MarinePoiLayer.SizeOf(MarinePoiCategory.Pier)).IsEqualTo(26f);
        await Assert.That(MarinePoiLayer.SizeOf(MarinePoiCategory.PumpOut)).IsEqualTo(22f);
    }

    [Test]
    public async Task It_Names_The_Kinds_Of_Harbour_That_Are_Shown_With_A_Name()
    {
        var rig = new MarkRig();
        (bool, bool) Named() => (rig.Pois.NamesMarinas, rig.Pois.NamesHarbours);
        rig.Pois.SetMarinePois([Poi(rig, "n1", 300, 300, name: "Marina Ona"), Poi(rig, "n2", 400, 300, MarinePoiCategory.Harbour),
            Poi(rig, "n3", 500, 300, MarinePoiCategory.Fuel, "Fuel")]);
        await Assert.That(Named()).IsEqualTo((false, false));
        rig.Pois.SetMarinePoisVisible(true);
        await Assert.That(Named()).IsEqualTo((true, false));
        rig.Pois.SetMarinePois([Poi(rig, "n2", 400, 300, MarinePoiCategory.Harbour, "Ona Harbour")]);
        await Assert.That(Named()).IsEqualTo((false, true));
        // The vessels' names are off, and the marks' with them.
        rig.Pois.SetNamesShown(false);
        await Assert.That(Named()).IsEqualTo((false, false));
    }

    [Test]
    public async Task Pois_Are_Hidden_Until_A_Category_Is_On_And_Hiding_Keeps_Them()
    {
        var rig = new MarkRig();
        rig.Pois.SetMarinePois([Poi(rig, "n1", 300, 300, name: "Marina Ona")]);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Pois.Set.Batch)).IsFalse();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(300, 300), PointerKind.Touch).IsHit).IsFalse();

        rig.Pois.SetMarinePoisVisible(true);
        rig.Bridge.Settle();
        await IsAt(rig.QuadPoints(rig.Pois.Set.Batch).Single(), 300, 300);
        await Assert.That(rig.PlacedFor(rig.Pois.Set).Single().Text).IsEqualTo("Marina Ona");

        rig.Pois.SetMarinePoisVisible(false);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Pois.Set.Batch)).IsFalse();
        await Assert.That(rig.PlacedFor(rig.Pois.Set)).IsEmpty();
        await Assert.That(rig.Pois.Set.Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_Same_Array_Pushed_Again_Asks_For_No_Frame()
    {
        var rig = new MarkRig();
        var pois = new MarinePoiPayload[300];
        for (int i = 0; i < pois.Length; i++)
            pois[i] = Poi(rig, "n" + i, 10 + i * 3, 50 + i % 11 * 60, (MarinePoiCategory)(i % 9), "POI " + i);
        rig.Pois.SetMarinePoisVisible(true);
        rig.Pois.SetMarinePois(pois);
        rig.Bridge.Settle();

        rig.Pois.SetMarinePoisVisible(true);
        rig.Pois.SetMarinePois(pois);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task Pois_Without_An_Id_A_Position_Or_A_Known_Category_Are_Skipped()
    {
        var rig = new MarkRig();
        var (lat, lon) = rig.At(300, 300);

        rig.Pois.SetMarinePois([
            new MarinePoiPayload("", MarinePoiCategory.Fuel, lat, lon, null, NoTags),
            new MarinePoiPayload("n2", MarinePoiCategory.Fuel, double.NaN, lon, null, NoTags),
            new MarinePoiPayload("n3", (MarinePoiCategory)42, lat, lon, null, NoTags),
            new MarinePoiPayload("n4", MarinePoiCategory.Fuel, lat, lon, null, NoTags),
        ]);

        await Assert.That(rig.Pois.Set.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Names_Are_The_Lowest_Labels_And_Give_Way_To_An_Atons()
    {
        var rig = new MarkRig();
        rig.Pois.SetMarinePoisVisible(true);
        rig.Pois.SetMarinePois([Poi(rig, "n1", 400, 300, MarinePoiCategory.Fuel, "Fuel dock"), Poi(rig, "n2", 600, 500)]);
        // An AtoN whose name wants the same room.
        var (lat, lon) = rig.At(400, 300);
        rig.Atons.SetAtons([new AtonPayload("atons.a", lat, lon, AtonSymbol.Lateral, AtonSide.Port, false, "Red 5", null, null, "Red 5")]);
        rig.Bridge.Settle();

        ILabelSource source = rig.Pois.Set;
        var c = source.LabelCandidates.ToArray().Single();
        await Assert.That(c.Priority).IsEqualTo(LabelPriority.Poi);
        await Assert.That(source.DangerCount).IsEqualTo(0);
        await Assert.That(rig.PlacedFor(rig.Atons.Set).Single().Text).IsEqualTo("Red 5");
        await Assert.That(rig.PlacedFor(rig.Pois.Set)).IsEmpty();
    }

    [Test]
    public async Task A_Tap_On_A_Poi_Names_It_With_Its_Tags_And_The_Atons_Above_Win_At_Equal_Distance()
    {
        var rig = new MarkRig();
        var poi = new MarinePoiPayload("n9", MarinePoiCategory.Marina, rig.At(400, 300).Lat, rig.At(400, 300).Lon, "Marina",
            new Dictionary<string, string> { ["vhf_channel"] = "9" });
        rig.Pois.SetMarinePoisVisible(true);
        rig.Pois.SetMarinePois([poi]);
        rig.Bridge.Settle();

        var hit = rig.Host.HitTest(new ScreenPoint(405, 300), PointerKind.Touch);
        await Assert.That(rig.Pois.TryResolveHit(hit, out var tapped)).IsTrue();
        await Assert.That(tapped.Tags["vhf_channel"]).IsEqualTo("9");
        await Assert.That(rig.Atons.TryResolveHit(hit, out _)).IsFalse();

        // An AtoN on the same spot is drawn above it and takes the tap.
        var (lat, lon) = rig.At(400, 300);
        rig.Atons.SetAtons([new AtonPayload("atons.a", lat, lon, AtonSymbol.Special, AtonSide.None, false, "S", null, null)]);
        rig.Bridge.Settle();
        hit = rig.Host.HitTest(new ScreenPoint(405, 300), PointerKind.Touch);
        await Assert.That(rig.Atons.TryResolveHit(hit, out _)).IsTrue();
        await Assert.That(rig.Pois.TryResolveHit(hit, out _)).IsFalse();
    }

    [Test]
    public async Task The_Chart_Name_Switch_Hides_And_Restores_The_Names()
    {
        var rig = new MarkRig();
        rig.Pois.SetMarinePoisVisible(true);
        rig.Pois.SetMarinePois([Poi(rig, "n1", 300, 300, name: "Marina Ona")]);
        rig.Bridge.Settle();

        rig.Pois.SetNamesShown(false);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.Pois.Set)).IsEmpty();

        rig.Pois.SetNamesShown(true);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.Pois.Set).Single().Text).IsEqualTo("Marina Ona");
    }
}
