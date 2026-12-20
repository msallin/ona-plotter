using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins which chart list the catalog keeps after a fetch. The
/// load-bearing case: a built-ins-only answer (what ChartApi returns
/// for a server that is down or a charts plugin still scanning) never
/// replaces the server's charts.
/// </summary>
public class ChartListMergeTests
{
    private static SignalkChart Chart(string id) => new()
    {
        Identifier = id,
        Name = id,
        TilemapUrl = $"https://tile.example/{id}/{{z}}/{{x}}/{{y}}.png",
    };

    private static List<SignalkChart> BuiltIns() => [.. BuiltInCharts.All];

    private static List<SignalkChart> WithServer(params string[] ids) =>
        [.. BuiltInCharts.All, .. ids.Select(Chart)];

    [Test]
    public async Task HoldsServerCharts_Empty_Is_False() =>
        await Assert.That(ChartListMerge.HoldsServerCharts([])).IsFalse();

    [Test]
    public async Task HoldsServerCharts_Built_Ins_Only_Is_False() =>
        await Assert.That(ChartListMerge.HoldsServerCharts(BuiltIns())).IsFalse();

    [Test]
    public async Task HoldsServerCharts_One_Server_Chart_Is_True() =>
        await Assert.That(ChartListMerge.HoldsServerCharts([Chart("sk-a")])).IsTrue();

    [Test]
    public async Task Apply_First_Answer_Replaces_The_Empty_List()
    {
        var fetched = BuiltIns();

        var held = ChartListMerge.Apply([], fetched);

        await Assert.That(held).IsSameReferenceAs(fetched);
    }

    [Test]
    public async Task Apply_Server_Answer_Replaces_Built_Ins_Only()
    {
        var fetched = WithServer("sk-a");

        var held = ChartListMerge.Apply(BuiltIns(), fetched);

        await Assert.That(held).IsSameReferenceAs(fetched);
    }

    [Test]
    public async Task Apply_Built_Ins_Answer_Never_Replaces_Server_Charts()
    {
        // The server's charts are listed; a late answer from a fetch
        // that failed (built-ins only) must not take them away.
        var current = WithServer("sk-a", "sk-b");

        var held = ChartListMerge.Apply(current, BuiltIns());

        await Assert.That(held).IsSameReferenceAs(current);
    }

    [Test]
    public async Task Apply_Same_Ids_Keeps_The_Current_List()
    {
        // A retry that answers built-ins again changes nothing, so the
        // catalog raises no Changed for it.
        var current = BuiltIns();

        var held = ChartListMerge.Apply(current, BuiltIns());

        await Assert.That(held).IsSameReferenceAs(current);
    }

    [Test]
    public async Task Apply_Different_Server_Charts_Replace_The_List()
    {
        var fetched = WithServer("sk-c");

        var held = ChartListMerge.Apply(WithServer("sk-a"), fetched);

        await Assert.That(held).IsSameReferenceAs(fetched);
    }

    [Test]
    public async Task Apply_Same_Ids_In_Another_Order_Replace_The_List()
    {
        var fetched = WithServer("sk-b", "sk-a");

        var held = ChartListMerge.Apply(WithServer("sk-a", "sk-b"), fetched);

        await Assert.That(held).IsSameReferenceAs(fetched);
    }
}
