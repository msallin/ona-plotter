using OnaPlotter.Engine.Radar;
namespace OnaPlotter.Services.Bench;

/// <summary>
/// The alarm-latency probe a bench run switches on for its measured
/// window (<c>AlarmEvaluationDriver</c>): while <see cref="BenchMode"/> is
/// on every evaluation is timed and the slowest kept.
/// </summary>
public interface IAlarmBenchProbe
{
    /// <summary>Switching it on resets the maximum.</summary>
    bool BenchMode { get; set; }

    /// <summary>Slowest evaluation in ms since <see cref="BenchMode"/>
    /// went on; null while it is off.</summary>
    double? MaxEvaluationMs { get; }
}

/// <summary>
/// The radar overlays' spoke-stream states (<c>RadarOverlayManager</c>),
/// which tell a bench run whether radar was painting during it.
/// </summary>
public interface IRadarStreamStatus
{
    /// <summary>Last reported state per open overlay
    /// (<see cref="Radar.SpokeStreamState"/> strings).</summary>
    IReadOnlyDictionary<string, string> SpokeStreamStates { get; }

    /// <summary>Raised after any change, including a stream state.</summary>
    event Action? OnChanged;
}
