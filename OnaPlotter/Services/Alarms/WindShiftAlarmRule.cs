using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>WIND SHIFT: the TWD has moved more than the configured threshold
/// within the lookback window. Transient - latches on the banner until
/// the user dismisses, since the underlying condition (a large shift
/// over X minutes) is a point-in-time event, not a steady state.
///
/// The window is cut into tenths, each the mean of its samples, so that a
/// gust is no shift. Each finished tenth is compared with all before it in
/// the window: a shift counts wherever in the window it began. Missing wind
/// adds nothing, and what was there before ages out.
///
/// Light-wind gate: when the user has set a minimum TWS and the live
/// reading is below it, the rule skips evaluation AND forgets the wind so far.
/// Reason: TWD is computed from AWS + heading + SOG; in light air the
/// heading / SOG noise dominates and a 40 deg "shift" between two
/// near-zero wind samples is not a tactical event. When real wind returns,
/// the window starts afresh rather than measuring against a stale
/// before-becalmed bearing.
///
/// <para>Null TWS handling: signalk-derived-data publishes
/// <c>environment.wind.speedTrue</c> = null on ticks where it can't
/// derive TWS (typically: SOG is missing or zero, so AWS-minus-boat-
/// motion can't be computed). That null is functionally identical to
/// "below threshold" - the wind data is unreliable and the helm
/// asked the gate to suppress on unreliable data. We track whether
/// TWS has EVER been live this session: once we've seen a non-null
/// TWS, a later null is treated as below-threshold (suppressed).
/// First-call null (TWS path absent) preserves the bypass so installs
/// without TWS publishing don't silently lose every wind-shift alarm.
/// </para>
/// </summary>
public sealed class WindShiftAlarmRule : SingleAlarmRule
{
    public override AlarmRuleId Id => AlarmRuleId.WindShift;
    private const string Title = "WIND SHIFT";
    public override int Priority => AlarmPriorities.WindShift;
    public override bool AutoClear => false;

    /// <summary>Cross-plotter publish path. Receivers derive
    /// Title="WIND" from the <c>environment.wind.*</c> prefix
    /// mapping.</summary>
    public override string? GetPublishPath(AlarmInfo alarm) =>
        "notifications.environment.wind.shift";

    private const int TenthsPerWindow = 10;

    /// <summary>The mean of the directions of one tenth of the window, taken
    /// on the circle so that north is no seam.</summary>
    private sealed class Tenth(long number)
    {
        private double _sin, _cos;

        /// <summary>Counted from the start of the watch; a gap leaves numbers
        /// out.</summary>
        public long Number { get; } = number;

        public void Add(double radians)
        {
            _sin += Math.Sin(radians);
            _cos += Math.Cos(radians);
        }

        public double MeanDeg => Math.Atan2(_sin, _cos) * 180.0 / Math.PI;
    }

    /// <summary>Oldest first; the last one is still filling.</summary>
    private readonly List<Tenth> _tenths = [];
    private DateTime _start;
    private double _lookback;
    /// <summary>The last finished tenth when it was the first over the
    /// threshold: a shift, or a gust. The one the wind turned in holds both
    /// directions and can't tell how far it went, so the next one
    /// decides.</summary>
    private Tenth? _suspect;
    /// <summary>Sticks to true on first non-null TWS observation.
    /// Distinguishes "server doesn't publish TWS at all" (always-null,
    /// bypass the gate) from "TWS was live but went null this tick"
    /// (becalmed / SOG dropped, suppress the alarm).</summary>
    private bool _anyTwsSeen;

    public override AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        if (ctx.Data.WindDirectionTrue is not { } twd || !double.IsFinite(twd)) return null;

        // Light-wind gate. Only enforced when the user opted in (>0 kn).
        // A missing TWS path (never seen in this session) bypasses -
        // installs that don't publish TWS shouldn't silently lose all
        // wind-shift alarms. A null the server published after TWS was
        // live is treated as below-threshold: the SK plugin emits null
        // when it can't derive TWS (no SOG, becalmed), which is exactly
        // the condition the gate is meant to suppress. A TWS that merely
        // went silent (stale) says nothing about the wind, so it bypasses
        // like a missing one.
        var minTwsKn = ctx.Settings.WindShiftMinTrueWindSpeed;
        bool twsWithdrawn = ctx.Data.IsWithdrawn(InstrumentChannel.WindSpeedTrue);
        if (ctx.Data.WindSpeedTrue is double twsMsLive)
        {
            _anyTwsSeen = true;
            if (minTwsKn > 0)
            {
                double twsKn = twsMsLive * Format.MsToKnots;
                if (twsKn < minTwsKn)
                {
                    _tenths.Clear();
                    return null;
                }
            }
        }
        else if (minTwsKn > 0 && _anyTwsSeen && twsWithdrawn)
        {
            // TWS path is publishing nulls AFTER having been live -
            // treat as below-threshold so the helm doesn't get a
            // shift alarm fired on heading-noise TWD while becalmed.
            _tenths.Clear();
            return null;
        }

        double lookback = ctx.Settings.WindShiftLookbackMinutes;
        long number = (long)((ctx.Now - _start).TotalMinutes * TenthsPerWindow / lookback);
        // Another window, or a clock that was set back: the numbers mean
        // nothing any more.
        if (lookback != _lookback || (_tenths.Count > 0 && number < _tenths[^1].Number)) _tenths.Clear();
        _lookback = lookback;
        while (_tenths.Count > 0 && number - 1 - _tenths[0].Number > TenthsPerWindow) _tenths.RemoveAt(0);

        AlarmInfo? alarm = null;
        if (_tenths.Count == 0)
        {
            _start = ctx.Now;
            _suspect = null;
            _tenths.Add(new Tenth(0));
        }
        else if (number > _tenths[^1].Number)
        {
            alarm = JudgeFinishedTenth(ctx.Settings.WindShiftAlarmThreshold);
            _tenths.Add(new Tenth(number));
        }
        _tenths[^1].Add(twd);
        return alarm;
    }

    private AlarmInfo? JudgeFinishedTenth(double thresholdDeg)
    {
        var finished = _tenths[^1];
        double now = finished.MeanDeg;
        double shift = 0;
        foreach (var before in _tenths)
        {
            if (before != _suspect) shift = Math.Max(shift, Math.Abs(Angle.Delta(before.MeanDeg, now)));
        }

        bool isOver = shift > thresholdDeg;
        if (_suspect is not { } suspect)
        {
            if (isOver) _suspect = finished;
            return null;
        }
        _suspect = null;
        if (!isOver)
        {
            // A gust: nothing to measure the wind by.
            _tenths.Remove(suspect);
            return null;
        }
        // Measured from here on, so that one shift is told once.
        _tenths.RemoveRange(0, _tenths.Count - 1);
        return new AlarmInfo(
            Id,
            Title,
            $"TWD shifted {shift:F0}° in {_lookback:F0} min",
            AlarmSeverity.Warn);
    }
}
