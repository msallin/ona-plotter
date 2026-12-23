using Microsoft.AspNetCore.Components;
using OnaPlotter.Services.Bench;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The History page as the bake-off bench page (<c>/history?bench=loop|soak|ctxloss</c>,
/// plan WP-F6b): the page hosts a <c>BenchRunnerCard</c> and hands it
/// its map once the map and the chart list are ready. In bench mode the
/// page shows the map, skips loading a trip (the scene must not depend on
/// the server's history), and the run turns the two grid charts on.
/// Everything engine-specific stays behind <see cref="Services.Js.IHistoryMapJs"/>.
/// </summary>
public partial class History
{
    // The page's map element (historyMapDiv in the markup).
    private const string BenchMapElementId = "historyMapDiv";

    // The scene's charts above the base layers, bottom first.
    private static readonly string[] BenchGridCharts = [BenchScript.GridChartId, BenchScript.GridOverlayChartId];

    // The run the address asks for, or null outside bench mode; and the
    // map handed to it once ready.
    private BenchRequest? _bench;
    private BenchTarget? _benchTarget;

    /// <summary>From OnInitialized: a bench run shows the map whatever
    /// view the helm left the page in.</summary>
    private void InitBench()
    {
        _bench = BenchRequest.FromUri(Nav.Uri);
        if (_bench is not null) viewMode = "map";
    }

    /// <summary>From the first render, once the map and the chart list
    /// are in: hands the map to the bench card. True in bench mode, where
    /// the page then loads no trip.</summary>
    private bool OfferBenchTarget()
    {
        if (_bench is null || _map is null) return false;
        _benchTarget = new BenchTarget(_map.Kind, BenchPage.History, BenchMapElementId,
            _map.Bench, _map.TestApi, _map.Health, PrepareBenchPageAsync);
        StateHasChanged();
        return true;
    }

    /// <summary>Turns the grid charts on through the page's own chart
    /// toggle (per session, nothing persisted) and names what the map
    /// draws, bottom first: the base layers, then the charts.</summary>
    private async Task<IReadOnlyList<string>?> PrepareBenchPageAsync()
    {
        var drawn = new List<string>(BuiltInCharts.All.Count + 2);
        foreach (var chart in BuiltInCharts.All) drawn.Add(chart.Identifier);
        foreach (var id in BenchGridCharts)
        {
            var chart = availableCharts?.Find(c => c.Identifier == id);
            if (chart is null) continue;
            if (!enabledChartIds.Contains(id)) await ToggleChartAsync(chart, new ChangeEventArgs { Value = true });
            if (enabledChartIds.Contains(id)) drawn.Add(id);
        }
        return drawn;
    }
}
