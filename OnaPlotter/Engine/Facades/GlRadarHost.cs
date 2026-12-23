using OnaPlotter.Services.Radar;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The GL chart's <see cref="IRadarOverlayHost"/>, the one
/// <see cref="SwitchableRadarOverlayHost"/> points at for this engine. The
/// page attaches it before the engine starts, so it forwards to the host its
/// session hands it: none before the start and after the page leaves
/// (<see cref="NoRadarHost.NotStarted"/>: a start reports false, as for a
/// map that is not ready, with no reason, so the manager retries quietly),
/// the wired radar layer's while the engine runs
/// (<see cref="Follow"/>, <see cref="Release"/>). It forwards the stream
/// states of the host it follows only, and holds nothing of an engine after
/// <see cref="Release"/>.
/// </summary>
public sealed class GlRadarHost : IRadarOverlayHost
{
    private IRadarOverlayHost _current = NoRadarHost.NotStarted;

    public event Action<string, string>? SpokeStreamStateChanged;

    /// <summary>The host the calls go to now.</summary>
    public IRadarOverlayHost Current => _current;

    /// <summary>Forwards to <paramref name="host"/> (the started engine's
    /// radar) from now on.</summary>
    public void Follow(IRadarOverlayHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (ReferenceEquals(host, _current)) return;
        _current.SpokeStreamStateChanged -= Forward;
        _current = host;
        host.SpokeStreamStateChanged += Forward;
    }

    /// <summary>The engine is gone: back to <see cref="NoRadarHost.NotStarted"/>.
    /// Idempotent.</summary>
    public void Release() => Follow(NoRadarHost.NotStarted);

    public string? Unavailable => _current.Unavailable;

    public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default) =>
        _current.StartOverlayAsync(cfg, ct);

    public Task StopOverlayAsync(string radarId, CancellationToken ct = default) => _current.StopOverlayAsync(radarId, ct);

    public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default) =>
        _current.UpdateRangeAsync(radarId, range, ct);

    private void Forward(string radarId, string state) => SpokeStreamStateChanged?.Invoke(radarId, state);
}
