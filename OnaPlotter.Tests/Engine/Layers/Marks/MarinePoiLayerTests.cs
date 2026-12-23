using System.Text.Json;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine.Layers.Marks;

/// <summary>
/// <see cref="MarinePoiLayer"/> through <see cref="FakeGlBridge"/>: the OSM
/// marine points of interest of <c>marinePoiLayer.js</c> on the GL chart.
/// Hidden until a category is on, every category has its symbol in its own
/// box centred on the POI, the controller's re-push of the same array costs
/// nothing, names are the lowest labels, and a tap names the POI.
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

    private static async Task IsAt(ScreenPoint p, double x, double y, double within = 1e-3)
    {
        await Assert.That(p.X).IsEqualTo(x).Within(within);
        await Assert.That(p.Y).IsEqualTo(y).Within(within);
    }

    [Test]
    public async Task Every_Category_Has_Its_Own_Symbol_In_Its_Own_Box()
    {
        var rig = new MarkRig();
        var categories = Enum.GetValues<MarinePoiCategory>();
        await rig.Pois.SetMarinePoisVisibleAsync(true);
        await rig.Pois.SetMarinePoisAsync(categories.Select((c, i) => (object)Poi(rig, "n" + i, 60 + i * 100, 300, c)).ToArray());
        rig.Bridge.Frame();

        var sprites = rig.Sprites(rig.Pois.Set.Batch);
        var at = rig.On(rig.Pois.Set.Batch);
        await Assert.That(sprites.Select(s => s.Shape).Distinct().Count()).IsEqualTo(categories.Length);
        for (int i = 0; i < categories.Length; i++)
        {
            await Assert.That(sprites[i].Shape).IsEqualTo(MarinePoiLayer.ShapeOf(categories[i]));
            await Assert.That(sprites[i].SizePx).IsEqualTo((double)MarinePoiLayer.SizeOf(categories[i]));
            // Centred on the POI, whatever its box.
            await IsAt(at[i], 60 + i * 100, 300);
        }
        // The SVGs' own sizes.
        await Assert.That(MarinePoiLayer.SizeOf(MarinePoiCategory.Fuel)).IsEqualTo(28f);
        await Assert.That(MarinePoiLayer.SizeOf(MarinePoiCategory.Pier)).IsEqualTo(26f);
        await Assert.That(MarinePoiLayer.SizeOf(MarinePoiCategory.PumpOut)).IsEqualTo(22f);
        await Assert.That(() => MarinePoiLayer.ShapeOf((MarinePoiCategory)99)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Pois_Are_Hidden_Until_A_Category_Is_On_And_Hiding_Keeps_Them()
    {
        var rig = new MarkRig();
        await rig.Pois.SetMarinePoisAsync([Poi(rig, "n1", 300, 300, name: "Marina Ona")]);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Pois.Set.Batch)).IsFalse();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(300, 300), PointerKind.Touch).IsHit).IsFalse();

        await rig.Pois.SetMarinePoisVisibleAsync(true);
        rig.Bridge.Settle();
        await IsAt(rig.On(rig.Pois.Set.Batch).Single(), 300, 300);
        await Assert.That(rig.Placed(rig.Pois.Set).Single().Text).IsEqualTo("Marina Ona");

        await rig.Pois.SetMarinePoisVisibleAsync(false);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Pois.Set.Batch)).IsFalse();
        await Assert.That(rig.Placed(rig.Pois.Set)).IsEmpty();
        await Assert.That(rig.Pois.Set.Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_Controllers_Re_Push_Of_The_Same_Array_Costs_Nothing()
    {
        // MarinePoiController.ResetAsync re-pushes the visibility flag and
        // the array it last handed over.
        var rig = new MarkRig();
        var pois = new object[300];
        for (int i = 0; i < pois.Length; i++)
            pois[i] = Poi(rig, "n" + i, 10 + i * 3, 50 + i % 11 * 60, (MarinePoiCategory)(i % 9), "POI " + i);
        await rig.Pois.SetMarinePoisVisibleAsync(true);
        await rig.Pois.SetMarinePoisAsync(pois);
        rig.Bridge.Settle();

        await rig.Pois.SetMarinePoisVisibleAsync(true);
        await rig.Pois.SetMarinePoisAsync(pois);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Bridge.RecordLog = false;
        long allocated = Allocations.MinOf(() =>
        {
            rig.Pois.SetMarinePoisVisibleAsync(true);
            rig.Pois.SetMarinePoisAsync(pois);
        }, iterations: 10);

        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task Entries_That_Are_Not_Pois_Or_Have_No_Id_Or_Position_Are_Skipped()
    {
        var rig = new MarkRig();
        var (lat, lon) = rig.At(300, 300);

        await rig.Pois.SetMarinePoisAsync([
            new { id = "n1", category = "Fuel", lat, lon },
            new MarinePoiPayload("", MarinePoiCategory.Fuel, lat, lon, null, NoTags),
            new MarinePoiPayload("n2", MarinePoiCategory.Fuel, double.NaN, lon, null, NoTags),
            new MarinePoiPayload("n3", (MarinePoiCategory)42, lat, lon, null, NoTags),
            null!,
            new MarinePoiPayload("n4", MarinePoiCategory.Fuel, lat, lon, null, NoTags),
        ]);

        await Assert.That(rig.Pois.Set.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Names_Are_The_Lowest_Labels_And_Give_Way_To_An_Atons()
    {
        var rig = new MarkRig();
        await rig.Pois.SetMarinePoisVisibleAsync(true);
        await rig.Pois.SetMarinePoisAsync([Poi(rig, "n1", 400, 300, MarinePoiCategory.Fuel, "Fuel dock"), Poi(rig, "n2", 600, 500)]);
        // An AtoN whose name wants the same room.
        var (lat, lon) = rig.At(400, 300);
        await rig.Atons.SetAtonsAsync([new AtonPayload("atons.a", lat, lon, "Lateral", "Port", false, "Red 5", null, null, "Red 5")]);
        rig.Bridge.Settle();

        ILabelSource source = rig.Pois.Set;
        var c = source.LabelCandidates.ToArray().Single();
        await Assert.That(c.Priority).IsEqualTo(LabelPriority.Poi);
        await Assert.That(source.DangerCount).IsEqualTo(0);
        await Assert.That(rig.Placed(rig.Atons.Set).Single().Text).IsEqualTo("Red 5");
        await Assert.That(rig.Placed(rig.Pois.Set)).IsEmpty();
    }

    [Test]
    public async Task A_Tap_On_A_Poi_Names_It_With_Its_Tags_And_The_Atons_Above_Win_At_Equal_Distance()
    {
        var rig = new MarkRig();
        var poi = new MarinePoiPayload("n9", MarinePoiCategory.Marina, rig.At(400, 300).Lat, rig.At(400, 300).Lon, "Marina",
            new Dictionary<string, string> { ["vhf_channel"] = "9" });
        await rig.Pois.SetMarinePoisVisibleAsync(true);
        await rig.Pois.SetMarinePoisAsync([poi]);
        rig.Bridge.Settle();

        var hit = rig.Host.HitTest(new ScreenPoint(405, 300), PointerKind.Touch);
        await Assert.That(rig.Pois.TryResolveHit(hit, out var tapped)).IsTrue();
        await Assert.That(tapped.Tags["vhf_channel"]).IsEqualTo("9");
        await Assert.That(rig.Atons.TryResolveHit(hit, out _)).IsFalse();

        // An AtoN on the same spot is drawn above it and takes the tap.
        var (lat, lon) = rig.At(400, 300);
        await rig.Atons.SetAtonsAsync([new AtonPayload("atons.a", lat, lon, "Special", "None", false, "S", null, null)]);
        rig.Bridge.Settle();
        hit = rig.Host.HitTest(new ScreenPoint(405, 300), PointerKind.Touch);
        await Assert.That(rig.Atons.TryResolveHit(hit, out _)).IsTrue();
        await Assert.That(rig.Pois.TryResolveHit(hit, out _)).IsFalse();
    }

    [Test]
    public async Task The_Payload_Reaches_Leaflet_In_The_Shape_The_Anonymous_Projection_Had()
    {
        // The projection the controller made before the typed payload, under
        // the default and the interop (web, camelCase) options alike.
        var tags = new Dictionary<string, string> { ["contact:phone"] = "+49", ["Fee"] = "yes", ["opening_hours"] = "24/7" };
        foreach (var category in Enum.GetValues<MarinePoiCategory>())
        {
            foreach (string? name in new[] { null, "Marina \"Ona\"" })
            {
                var typed = new MarinePoiPayload("w12", category, 54.5, -10.25, name, tags);
                var anonymous = new { id = "w12", category = category.ToString(), lat = 54.5, lon = -10.25, name, tags };
                foreach (var options in new[] { JsonSerializerOptions.Default, new JsonSerializerOptions(JsonSerializerDefaults.Web) })
                {
                    await Assert.That(JsonSerializer.Serialize<object>(typed, options))
                        .IsEqualTo(JsonSerializer.Serialize<object>(anonymous, options));
                }
            }
        }
    }

    [Test]
    public async Task The_Chart_Name_Switch_Hides_And_Restores_The_Names()
    {
        var rig = new MarkRig();
        await rig.Pois.SetMarinePoisVisibleAsync(true);
        await rig.Pois.SetMarinePoisAsync([Poi(rig, "n1", 300, 300, name: "Marina Ona")]);
        rig.Bridge.Settle();

        rig.Pois.SetNamesShown(false);
        rig.Bridge.Settle();
        await Assert.That(rig.Placed(rig.Pois.Set)).IsEmpty();

        rig.Pois.SetNamesShown(true);
        rig.Bridge.Settle();
        await Assert.That(rig.Placed(rig.Pois.Set).Single().Text).IsEqualTo("Marina Ona");
    }
}
