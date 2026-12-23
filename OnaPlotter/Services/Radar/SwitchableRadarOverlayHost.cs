namespace OnaPlotter.Services.Radar;

/// <summary>
/// The app-wide <see cref="IRadarOverlayHost"/> that
/// <see cref="RadarOverlayManager"/> talks to. It forwards every call to
/// the host of the running chart engine (<see cref="JsRadarOverlayHost"/>
/// for Leaflet), which the engine factory hands over through
/// <see cref="Attach"/> once the engine's module exists. The manager is a
/// singleton that outlives Map page mounts and engine switches, so it
/// keeps one host and one event subscription for its whole life.
/// <para>Before the first <see cref="Attach"/> a start or range push
/// reports false (nothing delivered) so the manager retries on its next
/// pass, the contract of <see cref="IRadarOverlayHost"/>; a stop is a
/// no-op.</para>
/// </summary>
public sealed class SwitchableRadarOverlayHost : IRadarOverlayHost
{
    private IRadarOverlayHost? _inner;

    public event Action<string, string>? SpokeStreamStateChanged;

    /// <summary>The host calls go to now; null before the first
    /// <see cref="Attach"/>.</summary>
    public IRadarOverlayHost? Inner => _inner;

    /// <summary>Route calls and spoke-state events to
    /// <paramref name="inner"/>. Re-attaching the same host is a no-op;
    /// a different host replaces the previous one, whose later events
    /// are no longer forwarded. Overlays the previous host opened are
    /// not stopped here: the Map page tells the manager to forget them
    /// (<see cref="RadarOverlayManager.OnHostModuleReplaced"/>) and the
    /// old engine tears its overlays down with its map.</summary>
    public void Attach(IRadarOverlayHost inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (ReferenceEquals(_inner, inner)) return;
        if (_inner is not null) _inner.SpokeStreamStateChanged -= Forward;
        _inner = inner;
        inner.SpokeStreamStateChanged += Forward;
    }

    /// <summary>The attached host's reason; null before the first
    /// <see cref="Attach"/> (not attached yet is not "unavailable").</summary>
    public string? Unavailable => _inner?.Unavailable;

    public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
        => _inner is { } host ? host.StartOverlayAsync(cfg, ct) : Task.FromResult(false);

    public Task StopOverlayAsync(string radarId, CancellationToken ct = default)
        => _inner is { } host ? host.StopOverlayAsync(radarId, ct) : Task.CompletedTask;

    public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default)
        => _inner is { } host ? host.UpdateRangeAsync(radarId, range, ct) : Task.FromResult(false);

    private void Forward(string radarId, string state) => SpokeStreamStateChanged?.Invoke(radarId, state);
}
