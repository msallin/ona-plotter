using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Pure rules for the chart list <see cref="ChartCatalog"/> holds.
/// <c>ChartApi</c> answers every failed or early fetch (server down,
/// charts plugin still scanning its MBTiles) with the built-in OSM and
/// OpenSeaMap only, so a built-ins-only answer says nothing about the
/// server's charts and must never take them off the page.
/// </summary>
public static class ChartListMerge
{
    /// <summary>True when <paramref name="charts"/> holds a chart the
    /// Signal K server published, i.e. anything but the built-ins.</summary>
    public static bool HoldsServerCharts(IEnumerable<SignalkChart> charts) =>
        charts.Any(c => !BuiltInCharts.IsBuiltIn(c.Identifier));

    /// <summary>
    /// The list to hold once a fetch answered <paramref name="fetched"/>.
    /// Returns <paramref name="current"/> itself when nothing changes: a
    /// built-ins-only answer never replaces a list holding the server's
    /// charts, and an answer with the same ids in the same order adds
    /// nothing. Otherwise returns <paramref name="fetched"/>.
    /// </summary>
    public static IReadOnlyList<SignalkChart> Apply(
        IReadOnlyList<SignalkChart> current, IReadOnlyList<SignalkChart> fetched)
    {
        if (HoldsServerCharts(current) && !HoldsServerCharts(fetched)) return current;
        bool sameIds = current.Select(c => c.Identifier)
            .SequenceEqual(fetched.Select(c => c.Identifier), StringComparer.Ordinal);
        return sameIds ? current : fetched;
    }
}
