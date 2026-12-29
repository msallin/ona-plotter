using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// Single source of truth for time-windowed means and stats over the
/// chartplotter's nav channels. Holds one rolling buffer per channel
/// at a retention long enough to satisfy every consumer (HUD,
/// WindRose chips, future trend chips, ...) so the same sample
/// stream backs both the HUD's fixed 30 s SOG mean and a helm-picked
/// 60 min wind-stats query on the WindRose page, and no page samples
/// for itself.
///
/// <para>Convenience properties expose the canonical windows the HUD
/// renders today; <see cref="Tws"/> and friends expose the underlying
/// <see cref="RollingScalarSeries"/> directly so callers that need
/// other windows (WindRose's helm-picked chip, future trend chips)
/// can query the same buffer.</para>
/// </summary>
public interface INavigationAverages
{
    // ---- Underlying buffers (variable-window queries) ----------

    /// <summary>True wind speed (m/s) - 24 h retention.</summary>
    RollingScalarSeries Tws { get; }
    /// <summary>Apparent wind speed (m/s) - 24 h retention.</summary>
    RollingScalarSeries Aws { get; }
    /// <summary>True wind direction (radians, compass-from) - 24 h retention.</summary>
    RollingDirectionSeries Twd { get; }
    /// <summary>Apparent wind angle (radians, bow-relative ±π) - 24 h retention.
    /// Drives the smoothed AW arrow on the chart-HUD wind dial and
    /// the Wind page history chart in apparent-direction mode.</summary>
    RollingDirectionSeries Awa { get; }

    /// <summary>Apparent wind as pairs of angle and speed, for the wind rose -
    /// 24 h retention. <see cref="Awa"/> and <see cref="Aws"/> can't be paired
    /// afterwards: each takes its samples at times of its own.</summary>
    ApparentWindBuffer ApparentWind { get; }

    // ---- Convenience properties (canonical HUD windows) --------

    /// <summary>1-minute mean true wind speed (m/s); null until 50%
    /// of the window is covered.</summary>
    double? TwsMean1Min { get; }
    /// <summary>1-minute mean apparent wind speed (m/s).</summary>
    double? AwsMean1Min { get; }
    /// <summary>30-second mean SOG (m/s) - wave-noise smoothing.</summary>
    double? SogMean30Sec { get; }
    /// <summary>30-second mean speed through the water (m/s), smoothed as
    /// <see cref="SogMean30Sec"/>.</summary>
    double? StwMean30Sec { get; }
    /// <summary>30-second circular mean of <c>navigation.courseOverGroundTrue</c>
    /// in radians. Independent of the helm's true-vs-magnetic pick
    /// so the helm's CogReadoutSource / OwnCogVectorSource can mix
    /// "true smoothed" and "magnetic smoothed" without one buffer
    /// poisoning the other when the pick changes mid-passage.</summary>
    double? CogTrueMean30Sec { get; }
    /// <summary>30-second circular mean of
    /// <c>navigation.courseOverGroundMagnetic</c> in radians. See
    /// <see cref="CogTrueMean30Sec"/> for the per-axis rationale.</summary>
    double? CogMagneticMean30Sec { get; }
    /// <summary>The true COG (rad) while the boat holds a course, null in a
    /// turn and until some 16 s after it
    /// (<see cref="RollingDirectionSeries.Settled"/>).</summary>
    double? CogTrueSettled { get; }
    /// <summary><see cref="CogTrueSettled"/> of the magnetic COG.</summary>
    double? CogMagneticSettled { get; }
    /// <summary>30-second circular mean apparent wind angle (rad,
    /// bow-relative).</summary>
    double? AwaMean30Sec { get; }
    /// <summary>30-second circular mean true wind angle (rad,
    /// bow-relative).</summary>
    double? TwaMean30Sec { get; }

    /// <summary>
    /// Fills the wind buffers from the server's history where they have no
    /// samples of their own: the time before the app started, a sleep, an
    /// outage. The Wind page calls it at each visit, so the helm sees the
    /// recent shift trend and the gust / lull chips at once instead of
    /// waiting for live deltas. What the buffers hold already is not taken
    /// again.
    ///
    /// <para>Silent on transport failure (returns false) because a
    /// missing history seed should NEVER block the page rendering -
    /// live data still flows.</para>
    /// </summary>
    /// <param name="window">How far back to fetch. Callers re-seed with a
    /// larger window when the helm picks a longer history.</param>
    /// <param name="ct">Cancellation token (page unmount).</param>
    /// <returns>Whether the server had any history of that time.</returns>
    Task<bool> SeedWindAsync(TimeSpan window, CancellationToken ct = default);
}
