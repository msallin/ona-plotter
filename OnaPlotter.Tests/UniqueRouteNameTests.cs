using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the route-name disambiguation rule used when the Add Route
/// flow auto-suggests "Route yyyyMMdd". Helms create a handful of
/// routes per day; without a suffix the second one silently shares
/// the first's display name in the routes panel.
/// </summary>
public class UniqueRouteNameTests
{
    [Test]
    public async Task Suggest_NoCollision_ReturnsBaseName()
    {
        // Empty list: the base name is always free.
        var result = UniqueRouteName.Suggest("Route 20260427", []);
        await Assert.That(result).IsEqualTo("Route 20260427");

        // Populated list, no collision.
        var result2 = UniqueRouteName.Suggest(
            "Route 20260427", ["Route 20260101", "Crossing"]);
        await Assert.That(result2).IsEqualTo("Route 20260427");
    }

    [Test]
    [Arguments("Route 20260427", "Route 20260427", "Route 20260427 (2)")]
    [Arguments("crossing", "Crossing", "crossing")] // another casing is another route
    [Arguments("Crossing (2)", "Crossing (2)", "Crossing (2) (2)")] // odd, but unique
    public async Task Suggest_AgainstOneExistingName(string name, string existing, string expected)
    {
        var result = UniqueRouteName.Suggest(name, [existing]);
        await Assert.That(result).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Route 20260427 (3)", "Route 20260427 (4)")]
    [Arguments("Route 20260427 (5)", "Route 20260427 (3)")] // fills a gap
    public async Task Suggest_TakesTheFirstFreeNumber(string third, string expected)
    {
        var result = UniqueRouteName.Suggest(
            "Route 20260427",
            ["Route 20260427", "Route 20260427 (2)", third]);
        await Assert.That(result).IsEqualTo(expected);
    }

    [Test]
    public async Task Suggest_NullOrEmptyInExistingList_AreIgnored()
    {
        // SignalK occasionally returns a route resource with no name
        // (deleted-mid-list, plugin bug). Those can't collide with
        // anything; the helper should treat them as "not present".
        var result = UniqueRouteName.Suggest(
            "Route 20260427",
            ["", null!, "Route 20260427"]);
        await Assert.That(result).IsEqualTo("Route 20260427 (2)");
    }

    [Test]
    public async Task Suggest_When10000Collisions_FallsBackToBaseName()
    {
        // Pathological / corrupted data: every candidate from base+(2)
        // through base+(9999) is taken. The bounded loop falls back to
        // the base name unchanged rather than spinning forever or
        // throwing. Pinned so a refactor of the loop bound (e.g.
        // i < 100) silently changes the fallback behaviour and a future
        // ill-shaped existingNames input would surface differently.
        var taken = new HashSet<string> { "Base" };
        for (int i = 2; i < 10000; i++) taken.Add($"Base ({i})");

        var result = UniqueRouteName.Suggest("Base", taken);

        await Assert.That(result).IsEqualTo("Base");
    }
}
