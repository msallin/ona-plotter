using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Pure rules for the chart list <see cref="ChartCatalog"/> holds.
/// <c>ChartApi</c> answers a failed fetch with the built-ins only, and an
/// early one with the charts of the plugins that are ready: one that still
/// scans its files is missing without a word. So no answer alone says that a
/// chart is gone, and none takes one off the page.
/// </summary>
public static class ChartListMerge
{
    private static readonly IEqualityComparer<SignalkChart> Same =
        EqualityComparer<SignalkChart>.Create(static (a, b) => SameChart(a!, b!));

    /// <summary>True when <paramref name="charts"/> holds a chart the
    /// Signal K server published, i.e. anything but the built-ins.</summary>
    public static bool HoldsServerCharts(IEnumerable<SignalkChart> charts) =>
        charts.Any(c => !BuiltInCharts.IsBuiltIn(c.Identifier));

    /// <summary>
    /// The list to hold once a fetch answered <paramref name="fetched"/>.
    /// A server chart the answer lacks stays, after the answer's; the caller
    /// leaves out of <paramref name="current"/> what is known to be gone. Returns <paramref name="current"/>
    /// itself when nothing changes: the same charts in the same order (every
    /// field equal, see <see cref="SameChart"/>). Otherwise a changed name,
    /// tile URL, zoom range or bounds is never dropped.
    /// </summary>
    public static IReadOnlyList<SignalkChart> Apply(
        IReadOnlyList<SignalkChart> current, IReadOnlyList<SignalkChart> fetched)
    {
        var answered = new HashSet<string>(fetched.Select(c => c.Identifier), StringComparer.Ordinal);
        List<SignalkChart> kept = [.. current.Where(c => !BuiltInCharts.IsBuiltIn(c.Identifier) && !answered.Contains(c.Identifier))];
        if (kept.Count > 0) fetched = [.. fetched, .. kept];
        return current.SequenceEqual(fetched, Same) ? current : fetched;
    }

    /// <summary>
    /// True when two descriptors are the same chart with the same data.
    /// When adding a property to <see cref="SignalkChart"/>, compare it
    /// here; <c>ChartListMergeTests</c> changes every public property in
    /// turn and fails for one this misses.
    /// </summary>
    public static bool SameChart(SignalkChart a, SignalkChart b) =>
        a.Identifier == b.Identifier
        && a.Name == b.Name
        && a.Description == b.Description
        && a.Type == b.Type
        && a.Format == b.Format
        && a.TilemapUrl == b.TilemapUrl
        && a.Url == b.Url
        && a.MinZoom == b.MinZoom
        && a.MaxZoom == b.MaxZoom
        && SameList(a.Bounds, b.Bounds)
        && a.AllowUpscale == b.AllowUpscale
        && a.Attribution == b.Attribution
        && a.IsTrustedAttribution == b.IsTrustedAttribution
        && SameList(a.Layers, b.Layers)
        && SameList(a.ChartLayers, b.ChartLayers)
        && a.VectorStyleId == b.VectorStyleId
        && a.Opacity.Equals(b.Opacity);

    private static bool SameList<T>(T[]? a, T[]? b) where T : IEquatable<T> =>
        a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
}
