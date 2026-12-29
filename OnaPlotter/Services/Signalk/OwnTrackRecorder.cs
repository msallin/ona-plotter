using OnaPlotter.Models;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Samples the own-boat trail into <see cref="TrackBuffer"/> as self
/// data changes. TrackBuffer holds 1000 points; one per delta (1 Hz
/// typical, bursting to 3-5 Hz under heavy wind / depth traffic) would
/// fill it in 15-30 minutes of sailing. One point every 5 s stretches
/// it to ~83 minutes, enough to follow a typical day-sail. The live
/// position indicator still updates on every delta; only the persisted
/// trail is throttled.
/// </summary>
internal sealed class OwnTrackRecorder
{
    internal static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(5);

    /// <summary>Longest time between two recorded points of one unbroken
    /// trail: a sample interval plus the position's stale threshold. A
    /// longer gap is an outage (no point is recorded on a stale fix), and
    /// the trail breaks there.</summary>
    public static readonly TimeSpan MaxTrailGap = SampleInterval + InstrumentFreshness.PositionStaleAfter;

    private readonly NavigationData _data;
    private readonly TrackBuffer _track;
    private readonly TimeProvider _time;
    private long _lastSampleTicks;

    public OwnTrackRecorder(NavigationData data, TrackBuffer track, TimeProvider time)
    {
        _data = data;
        _track = track;
        _time = time;
    }

    /// <summary>Called after a self delta changed
    /// <see cref="NavigationData"/>. Records a point when there is a fresh
    /// fix and at least <see cref="SampleInterval"/> passed since the last
    /// one, or the clock was set back. A stale fix records nothing: a dead
    /// GPS must leave a gap in the trail, not a run of points parked at its
    /// last position.</summary>
    public void OnSelfDataChanged()
    {
        if (_data.IsPositionStale) return;
        if (_data.Latitude is not double lat || _data.Longitude is not double lon) return;

        var now = _time.GetUtcNow();
        long sinceLast = now.UtcTicks - Interlocked.Read(ref _lastSampleTicks);
        if (sinceLast >= 0 && sinceLast < SampleInterval.Ticks) return;
        Interlocked.Exchange(ref _lastSampleTicks, now.UtcTicks);

        _track.Add(new TrackPoint(
            now.UtcDateTime,
            lat,
            lon,
            _data.SpeedOverGround,
            // Recorded true north whatever the helm reads: the History
            // page draws and GPX exports (<course>, degrees true) this.
            OnaPlotter.Utilities.ChartRotation.CourseTrueRad(_data),
            OnaPlotter.Utilities.ChartRotation.HeadUpTrueRad(_data),
            _data.WindAngleApparent,
            _data.WindSpeedApparent,
            _data.WindSpeedTrue,
            _data.Depth,
            _data.WindDirectionTrue));
    }
}
