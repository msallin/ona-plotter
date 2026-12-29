using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// The app-wide <see cref="IRadarOverlayHost"/> that
/// <see cref="RadarOverlayManager"/> talks to. It forwards every call to the
/// radar layer of the running chart engine, which each Map page's session
/// hands over (<see cref="Attach"/>) once it is wired and takes back
/// (<see cref="Detach"/>) when the page leaves. The manager is a singleton
/// that outlives Map page mounts, so it keeps one host and one event
/// subscription for its whole life, and this one holds nothing of an engine
/// that is gone.
/// <para>While none is attached a start or push reports false (nothing
/// delivered), so the manager retries quietly on its next pass, the contract
/// of <see cref="IRadarOverlayHost"/>; a stop is a no-op.</para>
/// </summary>
public sealed class RadarOverlayHost : IRadarOverlayHost
{
    private IRadarOverlayHost? _inner;

    public event Action<string, RadarStreamState>? SpokeStreamStateChanged;

    /// <summary>The host calls go to now; null while no engine runs (tests).</summary>
    internal IRadarOverlayHost? Inner => _inner;

    /// <summary>Route calls and stream states to <paramref name="inner"/>
    /// instead of the host before it, if any. Overlays that one opened are
    /// not stopped here: the Map page tells the manager to forget them
    /// (<see cref="RadarOverlayManager.OnHostModuleReplaced"/>) and the
    /// old engine tears its overlays down with its map.</summary>
    public void Attach(IRadarOverlayHost inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (ReferenceEquals(_inner, inner)) return;
        if (_inner is { } old) Detach(old);
        _inner = inner;
        inner.SpokeStreamStateChanged += Forward;
    }

    /// <summary>The engine of <paramref name="inner"/> goes. Nothing happens
    /// when another one was attached since: a page that leaves late does not
    /// take the radar off the next page's chart.</summary>
    public void Detach(IRadarOverlayHost inner)
    {
        if (!ReferenceEquals(_inner, inner)) return;
        inner.SpokeStreamStateChanged -= Forward;
        _inner = null;
    }

    public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
        => _inner is { } host ? host.StartOverlayAsync(cfg, ct) : NotDelivered;

    public Task StopOverlayAsync(string radarId, CancellationToken ct = default)
        => _inner is { } host ? host.StopOverlayAsync(radarId, ct) : Task.CompletedTask;

    public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default)
        => _inner is { } host ? host.UpdateRangeAsync(radarId, range, ct) : NotDelivered;

    public Task<bool> UpdateAntennaOffsetAsync(string radarId, RadarAntennaOffset offset, CancellationToken ct = default)
        => _inner is { } host ? host.UpdateAntennaOffsetAsync(radarId, offset, ct) : NotDelivered;

    private void Forward(string radarId, RadarStreamState state) => SpokeStreamStateChanged?.Invoke(radarId, state);

    private static readonly Task<bool> NotDelivered = Task.FromResult(false);
}
