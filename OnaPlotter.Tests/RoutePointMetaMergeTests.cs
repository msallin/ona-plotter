using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins how a route's per-point names / descriptions follow their
/// points: through the edits the route editor records as origin
/// indices (<see cref="RoutePointMetaMerge.Apply"/>), and past
/// unreadable positions the chart skips
/// (<see cref="RoutePointMetaMerge.ForParsedRoute"/>).
/// </summary>
public class RoutePointMetaMergeTests
{
    private static readonly RoutePointMeta A = new("WP1", "a");
    private static readonly RoutePointMeta B = new("WP2", "b");
    private static readonly RoutePointMeta C = new("Buoy C", "c");
    private static readonly RoutePointMeta?[] Source = [A, B, C];

    // Order-sensitive, null-aware rendering for equality checks:
    // [A, null] -> "WP1/a|-".
    private static string Show(IEnumerable<RoutePointMeta?>? meta) =>
        meta is null ? "null" : string.Join("|", meta.Select(m => m is null ? "-" : $"{m.Name}/{m.Description}"));

    [Test]
    [Arguments(new[] { 0, 1, 2 })] // an unchanged route
    [Arguments(null)]
    [Arguments(new[] { 0, 1 })] // origins of another step: do not index past the end
    public async Task Apply_WhenTheCountsAgree_KeepsMetaByIndex(int[]? origins)
    {
        var result = RoutePointMetaMerge.Apply(Source, origins, 3);
        await Assert.That(Show(result)).IsEqualTo(Show(Source));
        await Assert.That(result).IsNotSameReferenceAs(Source);
    }

    [Test]
    public async Task Apply_InsertedPoint_HasNoMeta()
    {
        // Helm taps leg 1-2 to add a point between A and B.
        var result = RoutePointMetaMerge.Apply(Source, [0, -1, 1, 2], 4);
        await Assert.That(Show(result)).IsEqualTo(Show(new RoutePointMeta?[] { A, null, B, C }));
    }

    [Test]
    public async Task Apply_DeletedPoint_DropsItsEntry()
    {
        var result = RoutePointMetaMerge.Apply(Source, [0, 2], 2);
        await Assert.That(Show(result)).IsEqualTo(Show(new RoutePointMeta?[] { A, C }));
    }

    [Test]
    public async Task Apply_Reversed_MetaFollowsThePoints()
    {
        // Return leg: the PredictWind timestamps travel with their points.
        var result = RoutePointMetaMerge.Apply(Source, [2, 1, 0], 3);
        await Assert.That(Show(result)).IsEqualTo(Show(new RoutePointMeta?[] { C, B, A }));
    }

    [Test]
    public async Task Apply_NullSource_ReturnsNull()
    {
        await Assert.That(RoutePointMetaMerge.Apply(null, [0, 1], 2)).IsNull();
    }

    [Test]
    [Arguments(null, 4)]
    [Arguments(new[] { 0 }, 2)]
    public async Task Apply_WhenTheCountsDisagree_DropsMeta(int[]? origins, int pointCount) =>
        await Assert.That(RoutePointMetaMerge.Apply(Source, origins, pointCount)).IsNull();

    [Test]
    public async Task Apply_OriginOutOfRange_ReadsAsNoMeta()
    {
        var result = RoutePointMetaMerge.Apply(Source, [5, 1, int.MinValue], 3);
        await Assert.That(Show(result)).IsEqualTo(Show(new RoutePointMeta?[] { null, B, null }));
    }

    [Test]
    public async Task Apply_SourceShorterThanRoute_PadsWithNull()
    {
        // Another client stored fewer meta entries than points.
        var result = RoutePointMetaMerge.Apply([A], [0, 1, 2], 3);
        await Assert.That(Show(result)).IsEqualTo(Show(new RoutePointMeta?[] { A, null, null }));
    }

    [Test]
    public async Task Apply_EmptyRoute_ReturnsEmpty()
    {
        var result = RoutePointMetaMerge.Apply(Source, [], 0);
        await Assert.That(result!.Length).IsEqualTo(0);
    }

    private static SignalkRoute Route(string coordinates, string? meta)
    {
        var props = meta is null ? "{}" : "{\"coordinatesMeta\":" + meta + "}";
        var json = "{\"name\":\"r\",\"feature\":{\"type\":\"Feature\","
            + "\"geometry\":{\"type\":\"LineString\",\"coordinates\":" + coordinates + "},"
            + "\"properties\":" + props + "}}";
        return JsonSerializer.Deserialize<SignalkRoute>(json)!;
    }

    [Test]
    public async Task ForParsedRoute_WithoutGeometry_HasNoMeta()
    {
        var route = JsonSerializer.Deserialize<SignalkRoute>(
            """{"feature":{"type":"Feature","properties":{"coordinatesMeta":[{"name":"WP1"}]}}}""")!;

        await Assert.That(RoutePointMetaMerge.ForParsedRoute(route)).IsNull();
    }

    [Test]
    public async Task ForParsedRoute_AllPositionsReadable_MetaAsStored()
    {
        var route = Route("[[1,2],[3,4]]", """[{"name":"WP1","description":"a"},{"name":"X"}]""");
        var result = RoutePointMetaMerge.ForParsedRoute(route);
        await Assert.That(result!.Length).IsEqualTo(2);
        await Assert.That(result[0]!.Description).IsEqualTo("a");
        await Assert.That(result[1]!.Name).IsEqualTo("X");
    }

    [Test]
    // the middle position is unreadable: the third text stays on the third
    // point
    [Arguments("[[1,2],[null,4],[5,6]]", """[{"description":"a"},{"description":"b"},{"description":"c"}]""", "/a|/c")]
    [Arguments("[[1,2],[3,4],[5,6]]", """[{"description":"a"}]""", "/a|-|-")]
    public async Task ForParsedRoute_KeepsTheMetaOnItsPoint(string coordinates, string meta, string expected)
    {
        var route = Route(coordinates, meta);
        var result = RoutePointMetaMerge.ForParsedRoute(route);
        await Assert.That(Show(result)).IsEqualTo(expected);
    }

    [Test]
    public async Task ForParsedRoute_NoMeta_ReturnsNull()
    {
        await Assert.That(RoutePointMetaMerge.ForParsedRoute(Route("[[1,2],[3,4]]", null))).IsNull();
    }
}
