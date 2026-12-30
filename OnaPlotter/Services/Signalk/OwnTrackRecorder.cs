using OnaPlotter.Models;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Samples the own-boat trail into <see cref="TrackBuffer"/> as self data
/// changes. The buffer holds 1000 points: one per delta would fill it in about
/// 17 minutes at 1 Hz, and in 3 to 6 at the 3 to 5 Hz of a busy bus. One every
/// 5 s makes it about 83 minutes. The boat's own symbol follows every delta.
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
