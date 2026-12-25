using Microsoft.Extensions.Hosting;
using OnaPlotter.Models;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The vector base map: always listed, while its tile address
/// (<see cref="OpenFreeMapSource"/>) is asked for only as long as the helm has
/// the map switched on, so nobody else's plotter talks to its server.
///
/// <para>Threading: everything runs on the renderer's context.</para>
/// </summary>
public sealed class VectorBaseMap : IHostedService
{
    private readonly IChartSettings _settings;
    private readonly OpenFreeMapSource _source;

    public VectorBaseMap(IChartSettings settings, OpenFreeMapSource source)
    {
        _settings = settings;
        _source = source;
    }

    /// <summary>The chart to list. Its address is null until one is
    /// known.</summary>
    public SignalkChart Chart => BuiltInCharts.VectorBase(_source.Template);

    /// <summary><see cref="Chart"/> changed.</summary>
    public event Action? Changed
    {
        add => _source.Changed += value;
        remove => _source.Changed -= value;
    }

    /// <summary>The map is switched on or off. The same again changes
    /// nothing.</summary>
    public void SetWanted(bool wanted)
    {
        // Never throws, and the chart is listed without waiting for it.
        if (wanted) _ = _source.StartAsync();
        else _source.Stop();
    }

    /// <summary>Goes by the saved choice; the settings must be
    /// loaded.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        SetWanted(_settings.EnabledChartIds.Contains(BuiltInCharts.OsmVectorIdentifier));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _source.Stop();
        return Task.CompletedTask;
    }
}
