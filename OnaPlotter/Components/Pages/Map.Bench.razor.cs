using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The chart page as the bench page for the Leaflet rotation baseline
/// (<c>/map?bench=loop|soak|ctxloss</c>, plan WP-F6b): the History map is
/// north-up only on Leaflet, so Leaflet's rows for a turning chart are
/// measured here, through the same <see cref="IBenchApi"/> scene and the
/// same runner. The page stays the live chart page (own boat, AIS,
/// charts as the helm has them); for the run it stops following the boat
/// and stops turning with it, so only the bench camera moves the chart.
/// </summary>
public partial class Map
{
    private BenchRequest? _bench;
    private BenchTarget? _benchTarget;
    private string? _benchUnavailable;

    /// <summary>From the end of the first-render bootstrap: hosts the
    /// bench card when the address asks for a run and hands it the map.</summary>
    private void OfferBenchTarget()
    {
        _bench = BenchRequest.FromUri(Nav.Uri);
        if (_bench is null || _surfaces is null) return;
        if (_surfaces.Bench is { } bench)
        {
            _benchTarget = new BenchTarget(_surfaces.Kind, BenchPage.Map, MapElementId, bench,
                _surfaces.TestApi, _surfaces.Health, PrepareBenchPageAsync);
        }
        else
        {
            _benchUnavailable = $"{MapEngine.DisplayName(_surfaces.Kind)} has no bench scene on the chart page; run it on /history.";
        }
        StateHasChanged();
    }

    /// <summary>North-up and not following, written to the map only (the
    /// helm's saved choices are untouched; a reload brings them back).
    /// The run then turns the chart itself. The charts drawn are the
    /// helm's, so the page names none.</summary>
    private async Task<IReadOnlyList<string>?> PrepareBenchPageAsync()
    {
        if (_controlsJs is not null)
        {
            await _controlsJs.SetFollowAsync(false);
            await _controlsJs.SetMapOrientationAsync("north");
        }
        return null;
    }
}
