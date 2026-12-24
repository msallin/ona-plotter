using Microsoft.Extensions.Hosting;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The vector base map as the setting has it
/// (<see cref="Settings.IVectorBaseSettings.VectorBasePrototype"/>): while on,
/// <see cref="Chart"/> is its descriptor and <see cref="OpenFreeMapSource"/>
/// keeps the tile address up to date; while off there is no chart and nothing
/// is asked of the internet.
///
/// <para>Threading: everything runs on the renderer's context.</para>
/// </summary>
public sealed class VectorBaseMap : IHostedService, IDisposable
{
    private readonly IAppSettings _settings;
    private readonly OpenFreeMapSource _source;
    private bool _started;
    private bool _on;

    public VectorBaseMap(IAppSettings settings, OpenFreeMapSource source)
    {
        _settings = settings;
        _source = source;
    }

    /// <summary>The chart to list, null while switched off. Its address is
    /// null until one is known.</summary>
    public SignalkChart? Chart => _on ? BuiltInCharts.VectorBase(_source.Template) : null;

    /// <summary><see cref="Chart"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Follows the setting from now on; the settings must be
    /// loaded.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_started) return Task.CompletedTask;
        _started = true;
        _settings.OnSettingsChanged += FollowSetting;
        _source.Changed += HandleSourceChanged;
        FollowSetting();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _settings.OnSettingsChanged -= FollowSetting;
        _source.Changed -= HandleSourceChanged;
        _source.Stop();
    }

    private void FollowSetting()
    {
        if (_settings.VectorBasePrototype == _on) return;
        _on = !_on;
        // Never throws, and the chart is listed without waiting for it.
        if (_on) _ = _source.StartAsync();
        else _source.Stop();
        Changed?.Invoke();
    }

    private void HandleSourceChanged()
    {
        if (_on) Changed?.Invoke();
    }
}
