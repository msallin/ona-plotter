using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the per-waypoint text <see cref="RoutePointLabels"/> builds for
/// the chart tooltips and the route-edit list from a route's
/// coordinatesMeta.
/// </summary>
public class RoutePointLabelsTests
{
    [Test]
    public async Task GenericNameWithDescription_ShowsTheDescription()
    {
        // Imported PredictWind point read back from the server.
        var labels = RoutePointLabels.Build([new RoutePointMeta("WP3", "2026-12-15 16:00 · TWS 13.9 kn")], 1);
        await Assert.That(labels[0]).IsEqualTo("2026-12-15 16:00 · TWS 13.9 kn");
    }

    [Test]
    public async Task CustomNameOnly_ShowsTheName()
    {
        var labels = RoutePointLabels.Build([new RoutePointMeta("Buoy A", null)], 1);
        await Assert.That(labels[0]).IsEqualTo("Buoy A");
    }

    [Test]
    public async Task CustomNameAndDescription_Joined()
    {
        var labels = RoutePointLabels.Build([new RoutePointMeta(" Buoy A ", " Leave to port ")], 1);
        await Assert.That(labels[0]).IsEqualTo("Buoy A · Leave to port");
    }

    [Test]
    public async Task GenericNameOnly_NoLabel()
    {
        var labels = RoutePointLabels.Build([new RoutePointMeta("WP1", null), new RoutePointMeta("wp12", "  ")], 2);
        await Assert.That(labels[0]).IsNull();
        await Assert.That(labels[1]).IsNull();
    }

    [Test]
    public async Task NullEntryAndBlankFields_NoLabel()
    {
        var labels = RoutePointLabels.Build([null, new RoutePointMeta(null, null), new RoutePointMeta("", "")], 3);
        await Assert.That(labels.All(l => l is null)).IsTrue();
    }

    [Test]
    public async Task MetaShorterThanRoute_PadsWithNull()
    {
        var labels = RoutePointLabels.Build([new RoutePointMeta(null, "a")], 3);
        await Assert.That(labels.Length).IsEqualTo(3);
        await Assert.That(labels[0]).IsEqualTo("a");
        await Assert.That(labels[2]).IsNull();
    }

    [Test]
    public async Task MetaLongerThanRoute_Truncated()
    {
        var labels = RoutePointLabels.Build([new RoutePointMeta(null, "a"), new RoutePointMeta(null, "b")], 1);
        await Assert.That(labels.Length).IsEqualTo(1);
    }

    [Test]
    public async Task NullMeta_AllNull()
    {
        var labels = RoutePointLabels.Build(null, 2);
        await Assert.That(labels.Length).IsEqualTo(2);
        await Assert.That(RoutePointLabels.Any(labels)).IsFalse();
    }

    [Test]
    public async Task Any_TrueWhenOneLabelSet()
    {
        await Assert.That(RoutePointLabels.Any([null, "x"])).IsTrue();
        await Assert.That(RoutePointLabels.Any([])).IsFalse();
    }
}
