using Microsoft.Extensions.Hosting;
using OnaPlotter.Models;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The vector base map: always listed, while its tile address
/// (<see cref="OpenFreeMapSource"/>) is asked for only as long as something
/// draws the map, the helm's choice on the chart or a page that holds it
/// (<see cref="Hold"/>), so nobody else's plotter talks to its server.
///
/// <para>Threading: everything runs on the renderer's context.</para>
/// </summary>
public sealed class VectorBaseMap : IHostedService
{
    private readonly IChartSettings _settings;
    private readonly OpenFreeMapSource _source;
    private bool _wanted;
    private int _holds;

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

    /// <summary>The map is switched on or off on the chart. The same again
    /// changes nothing.</summary>
    public void SetWanted(bool wanted)
    {
        _wanted = wanted;
        Apply();
    }

    /// <summary>Keeps the address asked for, whatever the choice on the chart,
    /// until the result is disposed: for a page that always draws the
    /// map.</summary>
    public IDisposable Hold()
    {
        _holds++;
        Apply();
        return new Holding(this);
    }

    private void Apply()
    {
        // Never throws, and the chart is listed without waiting for it.
        if (_wanted || _holds > 0) _ = _source.StartAsync();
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

    private sealed class Holding(VectorBaseMap map) : IDisposable
    {
        private VectorBaseMap? _map = map;

        public void Dispose()
        {
            if (_map is not { } held) return;
            _map = null;
            held._holds--;
            held.Apply();
        }
    }
}
