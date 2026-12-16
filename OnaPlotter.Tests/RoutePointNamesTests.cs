using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the route point names written into coordinatesMeta. They become
/// NMEA 0183 waypoint ids, so every name must be non-empty, distinct and
/// free of NMEA reserved characters.
/// </summary>
public class RoutePointNamesTests
{
    [Test]
    [Arguments("WP1", true)]
    [Arguments("wp12", true)]
    [Arguments("WP007", true)]
    [Arguments("WP", false)]
    [Arguments("WP 3", false)]
    [Arguments("WP3a", false)]
    [Arguments("Buoy", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task IsGeneric(string? name, bool expected)
    {
        await Assert.That(RoutePointNames.IsGeneric(name)).IsEqualTo(expected);
    }

    [Test]
    public async Task Resolve_NullMeta_IsWp1ToWpN()
    {
        await Assert.That(RoutePointNames.Resolve(null, 3)).IsEquivalentTo(new[] { "WP1", "WP2", "WP3" });
    }

    [Test]
    public async Task Resolve_ZeroCount_IsEmpty()
    {
        await Assert.That(RoutePointNames.Resolve(null, 0).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Resolve_CustomNamesKept_GenericRenumbered()
    {
        RoutePointMeta?[] meta =
        [
            new("WP7", null),       // generic -> renumbered
            new("Buoy A", "red"),   // custom -> kept
            null,                   // missing -> generic
            new("  ", null),        // blank -> generic
            new(null, "desc only"), // no name -> generic
        ];
        await Assert.That(RoutePointNames.Resolve(meta, 5))
            .IsEquivalentTo(new[] { "WP1", "Buoy A", "WP3", "WP4", "WP5" });
    }

    [Test]
    public async Task Resolve_ReservedCharactersRemoved()
    {
        RoutePointMeta?[] meta = [new(" A,B*C$D!E\\F^G~H\r\n ", null), new(",*", null), new("WP,9", null)];
        // Empty after cleaning -> generic; "WP,9" cleans to the generic "WP9" -> renumbered.
        await Assert.That(RoutePointNames.Resolve(meta, 3))
            .IsEquivalentTo(new[] { "ABCDEFGH", "WP2", "WP3" });
    }

    [Test]
    public async Task Resolve_DuplicateCustomName_FallsBackToGeneric()
    {
        RoutePointMeta?[] meta = [new("Buoy", null), new("buoy", null), new("Buoy", null)];
        await Assert.That(RoutePointNames.Resolve(meta, 3))
            .IsEquivalentTo(new[] { "Buoy", "WP2", "WP3" });
    }

    [Test]
    public async Task Resolve_MetaShorterOrLongerThanCount()
    {
        RoutePointMeta?[] meta = [new("A", null)];
        await Assert.That(RoutePointNames.Resolve(meta, 3)).IsEquivalentTo(new[] { "A", "WP2", "WP3" });
        RoutePointMeta?[] longer = [new("A", null), new("B", null), new("C", null)];
        await Assert.That(RoutePointNames.Resolve(longer, 2)).IsEquivalentTo(new[] { "A", "B" });
    }

    [Test]
    public async Task Resolve_MessyMeta_NamesAreNonEmptyAndDistinct()
    {
        // Use case: a route another client wrote with repeated, blank,
        // generic-looking and reserved-character names, followed by an
        // NMEA autopilot. Every leg change must change the waypoint id.
        RoutePointMeta?[] meta =
        [
            new("WP2", null), new("WP2", null), new("Start", null), new("start", null),
            null, new("WP1", null), new("", null), new("Start,", null), new("Mark*", null), new("Mark", null),
        ];
        var names = RoutePointNames.Resolve(meta, 12);

        await Assert.That(names.Length).IsEqualTo(12);
        await Assert.That(names.All(n => n.Length > 0)).IsTrue();
        await Assert.That(names.Distinct(StringComparer.OrdinalIgnoreCase).Count()).IsEqualTo(12);
        await Assert.That(names.Any(n => n.IndexOfAny([',', '*']) >= 0)).IsFalse();
    }
}
