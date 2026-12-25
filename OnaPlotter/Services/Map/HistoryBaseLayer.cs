using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>One base tile layer of the History map. <paramref name="Overlay"/>
/// marks a seamark-style overlay (<see cref="OnaPlotter.Models.SignalkChart.IsOverlay"/>):
/// transparent where it has nothing, answering 404 for such tiles.</summary>
public sealed record HistoryBaseLayer(string Url, int MaxZoom, double Opacity, string Attribution, bool Overlay = false)
{
    /// <summary>The built-in charts, bottom to top.</summary>
    public static IReadOnlyList<HistoryBaseLayer> Defaults { get; } =
        [.. BuiltInCharts.All.Select(c => new HistoryBaseLayer(c.Url ?? "", c.MaxZoom ?? 19, c.Opacity, c.Attribution, c.IsOverlay))];
}
