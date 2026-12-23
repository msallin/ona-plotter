using OnaPlotter.Engine;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Bench;

/// <summary>
/// The map a bench run measures, as the page hosting it hands it to
/// <see cref="BenchRunner"/>: which engine and page, the map element (the
/// input probe's target and the measured viewport) and the engine's
/// surfaces the run drives. Built only from engine-neutral contracts, so
/// one runner measures Leaflet, Engine A and MapLibre alike.
/// </summary>
/// <param name="Engine">The engine under test; its stored spelling
/// (<see cref="MapEngine.ToStored"/>) is the result's <c>engine</c>.</param>
/// <param name="ElementId">Id of the map's DOM element.</param>
/// <param name="Bench">Puts the scene on the map.</param>
/// <param name="TestApi">Forces the context loss; an engine without a
/// GPU context hands <see cref="NoGpuContextTestApi.Instance"/>, which
/// makes the context-loss run not applicable.</param>
/// <param name="Health">The engine's first-frame and context signals.</param>
/// <param name="PreparePageAsync">Puts the page into its bench state
/// before the scene goes on (the History page turns the grid charts on;
/// the chart page stops following the boat and stops turning with it) and
/// returns the ids of the charts drawn, bottom first, or null when the
/// page cannot tell.</param>
public sealed record BenchTarget(
    MapEngineKind Engine,
    BenchPage Page,
    string ElementId,
    IBenchApi Bench,
    IMapTestApi TestApi,
    IMapEngineHealth Health,
    Func<Task<IReadOnlyList<string>?>> PreparePageAsync)
{
    /// <summary>True when the engine has a GPU context the context-loss
    /// run can take away (engines without one implement
    /// <see cref="IMapTestApi"/> as <see cref="NoGpuContextTestApi"/>).</summary>
    public bool HasGpuContext => !ReferenceEquals(TestApi, NoGpuContextTestApi.Instance);
}
