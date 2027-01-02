using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine.Layers.Marks;

public class CrowsNestLayerTests
{
    private static CrowsNestMark Mark(MarkRig rig, string id, double x, CrowsNestType type = CrowsNestType.Marina,
        string? name = null)
    {
        var (lat, lon) = rig.At(x, 300);
        return new CrowsNestMark(FakeCrowsNestNotesApi.Point(id, type, lat, lon, name), null);
    }

    [Test]
    public async Task A_Point_Is_Drawn_And_Hit_And_An_Empty_Snapshot_Takes_It_Off()
    {
        var rig = new MarkRig();
        var mark = Mark(rig, "a", 300);
        rig.CrowsNest.SetPoints([mark]);
        rig.Bridge.Settle();

        var sprite = rig.Sprites(rig.CrowsNest.Set.Batch).Single();
        await Assert.That(sprite.Shape).IsEqualTo(SpriteShape.CrowsNestMarina);
        var hit = rig.Host.HitTest(new ScreenPoint(300, 300), PointerKind.Mouse);
        await Assert.That(rig.CrowsNest.TryResolveHit(hit, out var tapped)).IsTrue();
        await Assert.That(tapped).IsSameReferenceAs(mark);

        rig.CrowsNest.SetPoints([]);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.CrowsNest.Set.Batch)).IsFalse();
    }

    // Advisory: a reported hazard is no alarm, and no more a Danger label than a marina.
    [Test]
    public async Task No_Point_Is_A_Danger_Label_And_Names_Follow_The_Toggle()
    {
        var rig = new MarkRig();
        rig.CrowsNest.SetPoints([Mark(rig, "h", 300, CrowsNestType.Hazard, "Wreck"),
            Mark(rig, "m", 600, name: "Marina Ona")]);
        rig.Bridge.Settle();

        var placed = rig.PlacedFor(rig.CrowsNest.Set);
        await Assert.That(placed.Select(p => p.Text)).IsEquivalentTo(["Wreck", "Marina Ona"]);
        await Assert.That(((ILabelSource)rig.CrowsNest.Set).DangerCount).IsEqualTo(0);

        rig.CrowsNest.SetNamesShown(false);
        rig.Bridge.Settle();
        await Assert.That(rig.PlacedFor(rig.CrowsNest.Set)).IsEmpty();
    }

    [Test]
    public async Task A_Marina_Point_Takes_No_Name_Off_The_Base_Map()
    {
        // MapNames leaves names out for these only.
        await Assert.That((object)new MarkRig().CrowsNest is IHarbourNames).IsFalse();
    }

    [Test]
    public async Task A_Point_Without_A_Name_Keeps_Its_Twins()
    {
        var rig = new MarkRig();
        var twin = new MarinePoiPayload("n1", MarinePoiCategory.Marina, 0, 0, "Gosport Marina",
            new Dictionary<string, string>());
        rig.CrowsNest.SetPoints([Mark(rig, "a", 300) with { Twin = twin }]);
        rig.Bridge.Settle();

        await Assert.That(rig.PlacedFor(rig.CrowsNest.Set).Select(p => p.Text)).IsEquivalentTo(["Gosport Marina"]);
    }
}
