using OnaPlotter.Engine.Radar;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The radar host while no engine runs: it opens nothing and reports false,
/// as for a map that is not ready, so <see cref="RadarOverlayManager"/>
/// retries quietly on its next pass.
/// </summary>
public sealed class NoRadarHost : IRadarOverlayHost
{
    public static NoRadarHost NotStarted { get; } = new();

    private NoRadarHost()
    {
    }

    /// <summary>Never raised: no overlay, no stream.</summary>
    public event Action<string, RadarStreamState>? SpokeStreamStateChanged { add { } remove { } }

    public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default) => NotOpened;

    public Task StopOverlayAsync(string radarId, CancellationToken ct = default) => Task.CompletedTask;

    public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default) => NotOpened;

    private static readonly Task<bool> NotOpened = Task.FromResult(false);
}
