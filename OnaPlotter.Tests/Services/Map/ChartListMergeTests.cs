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
    public async Task Apply_Changed_Built_Ins_Leave_The_Server_Charts_In_Place()
    {
        // The vector base map is switched on while the server is down, gets
        // its address, and is switched off again.
        IReadOnlyList<SignalkChart> held = WithServer("sk-a", "sk-b");

        foreach (string? url in new[] { null, "https://tiles.example/{z}/{x}/{y}.pbf" })
        {
            held = ChartListMerge.Apply(held, [.. BuiltInCharts.All, BuiltInCharts.VectorBase(url)]);
            await Assert.That(string.Join(",", held.Select(c => c.Identifier))).IsEqualTo("osm,openseamap,osm-vector,sk-a,sk-b");
            await Assert.That(held[2].GetTileUrl()).IsEqualTo(url);
        }
        held = ChartListMerge.Apply(held, BuiltIns());

        await Assert.That(string.Join(",", held.Select(c => c.Identifier))).IsEqualTo("osm,openseamap,sk-a,sk-b");
    }

    [Test]
    public async Task HoldsServerCharts_A_Server_Chart_Named_Like_The_Vector_Base_Map_Counts() =>
        await Assert.That(ChartListMerge.HoldsServerCharts([Chart(BuiltInCharts.OsmVectorIdentifier)])).IsTrue();

    [Test]
    public async Task Apply_Same_Built_Ins_Keep_The_Current_List()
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

    /// <summary>A fully populated server chart, so every field has a
    /// value a change can be told from.</summary>
    private static SignalkChart FullChart() => new()
    {
        Identifier = "sk-bahamas",
        Name = "Bahamas",
        Description = "Explorer chart",
        Type = "tilelayer",
        Format = "png",
        TilemapUrl = "http://pi:3000/charts/sk-bahamas/{z}/{x}/{y}",
        Url = "http://pi:3000/charts/sk-bahamas",
        MinZoom = 3,
        MaxZoom = 16,
        Bounds = [-80.0, 20.0, -72.0, 27.5],
        AllowUpscale = true,
        Attribution = "Explorer",
        IsTrustedAttribution = false,
        Opacity = 0.8,
    };

    private static readonly System.Reflection.PropertyInfo[] ChartProperties =
        [.. typeof(SignalkChart).GetProperties().Where(p => p.CanWrite)];

    public static IEnumerable<string> ChartPropertyNames() => ChartProperties.Select(p => p.Name);

    /// <summary>A value of the property's type that differs from the
    /// one <see cref="FullChart"/> sets.</summary>
    private static object? Changed(System.Reflection.PropertyInfo p, object? old) => old switch
    {
        string s => s + " (new)",
        int i => i + 1,
        double d => d + 0.1,
        bool b => !b,
        double[] a => a.Select(x => x + 1).ToArray(),
        null when p.PropertyType == typeof(string) => "set",
        _ => throw new InvalidOperationException(
            $"No changed value for {p.Name} ({p.PropertyType}); extend the test"),
    };

    [Test]
    public async Task Apply_A_Built_In_Just_Listed_Takes_The_Place_Of_A_Server_Chart_With_Its_Id()
    {
        // A server's own "osm-vector" is listed while the vector base map is
        // off. The panel's rows are keyed by the id.
        var fetched = new List<SignalkChart>([.. BuiltInCharts.All, BuiltInCharts.VectorBase("https://t.example/{z}/{x}/{y}.pbf")]);

        var held = ChartListMerge.Apply(WithServer("osm-vector", "sk-a"), fetched);

        await Assert.That(held.Select(c => c.Identifier)).IsEquivalentTo(["osm", "openseamap", "osm-vector", "sk-a"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(held[2].HasVectorStyle).IsTrue();
    }

    [Test]
    public async Task Apply_Equal_Copy_Keeps_The_Current_List()
    {
        var current = WithServerFull();

        var held = ChartListMerge.Apply(current, WithServerFull());

        await Assert.That(held).IsSameReferenceAs(current);
    }

    [Test]
    public async Task Apply_A_Changed_Field_Replaces_The_List()
    {
        // A server chart whose metadata changed (new tiles URL after a
        // plugin update, rescanned bounds) must reach the page.
        var fetched = WithServerFull();
        fetched[^1].TilemapUrl += "?v=2";

        var held = ChartListMerge.Apply(WithServerFull(), fetched);

        await Assert.That(held).IsSameReferenceAs(fetched);
    }

    [Test]
    [MethodDataSource(nameof(ChartPropertyNames))]
    public async Task SameChart_Sees_Every_Field(string property)
    {
        var chart = FullChart();
        var prop = ChartProperties.Single(p => p.Name == property);
        prop.SetValue(chart, Changed(prop, prop.GetValue(chart)));

        await Assert.That(ChartListMerge.SameChart(FullChart(), chart)).IsFalse();
    }

    [Test]
    public async Task SameChart_Bounds_Null_Differs_From_Empty()
    {
        var a = FullChart();
        var b = FullChart();
        a.Bounds = null;
        b.Bounds = [];

        await Assert.That(ChartListMerge.SameChart(a, b)).IsFalse();
    }

    private static List<SignalkChart> WithServerFull() => [.. BuiltInCharts.All, FullChart()];

    [Test]
    public async Task Apply_Same_Charts_In_Another_Order_Replace_The_List()
    {
        var fetched = WithServer("sk-b", "sk-a");

        var held = ChartListMerge.Apply(WithServer("sk-a", "sk-b"), fetched);

        await Assert.That(held).IsSameReferenceAs(fetched);
    }
}
