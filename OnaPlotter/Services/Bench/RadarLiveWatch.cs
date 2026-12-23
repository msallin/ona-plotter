using OnaPlotter.Engine.Radar;
namespace OnaPlotter.Services.Bench;

/// <summary>
/// Watches <see cref="IRadarStreamStatus"/> over a run and remembers
/// whether any overlay was <see cref="Radar.SpokeStreamState.Live"/> at
/// any point (<see cref="BenchResult.RadarOverlaysLive"/>). Dispose to
/// stop watching.
/// </summary>
public sealed class RadarLiveWatch : IDisposable
{
    private readonly IRadarStreamStatus _radar;

    public RadarLiveWatch(IRadarStreamStatus radar)
    {
        _radar = radar;
        _radar.OnChanged += Check;
        Check();
    }

    public bool WasLive { get; private set; }

    private void Check()
    {
        if (WasLive) return;
        foreach (var state in _radar.SpokeStreamStates.Values)
        {
            if (state == SpokeStreamState.Live)
            {
                WasLive = true;
                return;
            }
        }
    }

    public void Dispose() => _radar.OnChanged -= Check;
}
