using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>What ANCHOR TIDE lacks to judge the coming low water.</summary>
public enum AnchorTideInput
{
    None,
    TideHeight,
    LowWater,
    Depth,
    Draft,
}

/// <summary>
/// ANCHOR TIDE: warns when the boat is anchored and the lowest low water
/// predicted within the look-ahead window
/// (<see cref="Settings.IAlarmThresholds.AnchorTideHorizonHours"/>, default 24 h)
/// says the keel is likely to touch bottom. Needs both an active anchor
/// (SignalK anchor-alarm plugin) AND a tide plugin publishing
/// <c>environment.tide.heightNow</c> + <c>heightLow</c> + <c>timeLow</c>.
/// Goes silent when either is missing - there's no reasonable fallback
/// without tide data.
///
/// <para>Which low: every low in the window from the <c>tides</c>
/// resource (<see cref="NavigationData.TideForecast"/>), so a night that
/// spans two unequal lows is judged by the lower one. Without a usable
/// forecast (no resource, or one that doesn't match the published next
/// low and so may be in another datum) only the published next low is
/// judged. See <see cref="TidePrediction.LowestLowWater"/>.</para>
///
/// <para>Depth source preference:</para>
/// <list type="number">
///   <item><b>belowKeel</b> (preferred): if the bus publishes
///   <c>environment.depth.belowKeel</c>, the math collapses to
///   <c>clearance_at_LW = belowKeel - drop</c>. No draft / transducer-
///   offset bookkeeping needed - the instrument has already done it
///   and the value labelled "metres under keel" in the message is
///   literally that.</item>
///   <item><b>belowTransducer + draft</b> (fallback): when only
///   <c>environment.depth.belowTransducer</c> + <c>design.draft</c>
///   are on the bus, we approximate
///   <c>clearance_at_LW = belowTransducer - drop - draft</c>. This is
///   conservative by the (unmodelled) transducer-to-waterline offset,
///   which is always non-negative - the rule alarms slightly earlier
///   than physical reality. The threshold's safety margin absorbs
///   that bias.</item>
/// </list>
/// <para>A sounder that went quiet still counts for a short while
/// (<see cref="NavigationData.DepthBelowKeelLastKnown"/>).</para>
///
/// <para>Severity: Warn when LW clearance is below the margin but
/// still positive; Danger when the keel will touch. A station farther
/// than <see cref="TidePrediction.FarStationMeters"/> is named in the
/// message, never used to suppress it.</para>
/// </summary>
public sealed class AnchorTideAlarmRule(TimeProvider time) : SingleAlarmRule
{
    public override AlarmRuleId Id => AlarmRuleId.AnchorTide;
    private const string Title = "ANCHOR TIDE";

    public override int Priority => AlarmPriorities.AnchorTide;

    // Auto-clears when tide swings back up, you re-anchor deeper,
    // or the plugin stops publishing. No latching.
    public override bool AutoClear => true;

    /// <summary>Cross-plotter publish path. Sibling of
    /// <c>anchor.dragging</c> - both render under Title="ANCHOR"
    /// on receivers but the leaf differs so they clear independently.</summary>
    public override string? GetPublishPath(AlarmInfo alarm) =>
        "notifications.navigation.anchor.tide";

    // Once the helm dismisses ANCHOR TIDE, don't keep re-nagging every
    // 30s (the manager's default cooldown) - the warning is about a
    // predicted event hours away, so the helm's "yes, I know" sticks
    // for that low. It re-arms when the warning gets worse (Warn ->
    // Danger) or moves to an earlier low, once the dismissed low has
    // passed (the next night's
    // low is a new event; a 24 h look-ahead would otherwise let one
    // dismiss silence a multi-day stay), and when the anchor is lifted.
    private bool _dismissed;
    private AlarmSeverity _dismissedSeverity;
    private DateTime _dismissedLowUtc;

    // The low behind the last raised alarm, so a dismiss can name it.
    private AlarmSeverity _lastSeverity;
    private DateTime _lastLowUtc;

    public override AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        var d = ctx.Data;

        // Prerequisites: anchor down AND tide plugin feeding the bus.
        if (!d.AnchorActive)
        {
            // Anchor is up - reset the dismiss latch so the next
            // anchoring session starts with a clean rule.
            _dismissed = false;
            return null;
        }
        if (_dismissed && ctx.Now > _dismissedLowUtc) _dismissed = false;
        // Without enough data the rule stays dormant rather than guessing: a
        // quiet alarm beats a wrong one.
        if (MissingInput(d, ctx.Now) != AnchorTideInput.None) return null;
        if (FindShortLows(ctx) is not var (critical, worst)) return null;
        var severity = SeverityOf(critical.Clearance);
        // Still the dismissed warning, or a milder or later one: stay
        // quiet. A worse severity, or a low that now bites EARLIER than
        // the dismissed one (depth reading dropped, so an earlier low
        // reaches the severity), is news the helm hasn't acknowledged.
        // The tolerance absorbs a refetch re-timing the same low.
        if (_dismissed
            && severity <= _dismissedSeverity
            && critical.Low.TimeUtc >= _dismissedLowUtc - TidePrediction.MatchTimeTolerance)
            return null;
        _dismissed = false;
        _lastSeverity = severity;
        _lastLowUtc = critical.Low.TimeUtc;
        return WarningOf(critical, worst, ctx);
    }

    /// <summary>A low water that leaves less than the safety margin, and the
    /// water under the keel at it; 0 or less touches.</summary>
    private readonly record struct ShortLow(LowWater Low, double Clearance);

    private static AlarmSeverity SeverityOf(double clearance) =>
        clearance <= 0 ? AlarmSeverity.Danger : AlarmSeverity.Warn;

    /// <summary>Judges every low in the window, null when none is short. The
    /// critical one is the earliest at the worst severity, so a helm told
    /// "touches bottom" learns when it first happens; the worst one is the
    /// lowest. Needs the inputs <see cref="MissingInput"/> asks for.</summary>
    private static (ShortLow Critical, ShortLow Worst)? FindShortLows(in AlarmEvaluationContext ctx)
    {
        var d = ctx.Data;
        double heightNow = d.TideHeightNow!.Value;
        double clearanceNow = ClearanceNow(d)!.Value;
        double margin = ctx.Settings.AnchorTideSafetyMargin;

        ShortLow? critical = null;
        ShortLow? worst = null;
        foreach (var low in TidePrediction.LowWatersAhead(d.TideHeightLow, d.TideTimeLow,
                     d.TideForecast, ctx.Now, ctx.Settings.AnchorTideHorizonHours))
        {
            // Tidal change between now and this LW (positive = tide
            // falling). 1 m of tide drop = 1 m less water under the boat.
            double drop = heightNow - low.Level;
            if (drop <= 0) continue;               // never lower than now
            double clearance = clearanceNow - drop;
            // No alarm if we still have the safety margin.
            if (clearance >= margin) continue;
            var here = new ShortLow(low, clearance);
            if (worst is not { } w || clearance < w.Clearance) worst = here;
            if (critical is not { } c || SeverityOf(clearance) > SeverityOf(c.Clearance)) critical = here;
        }
        return critical is { } first && worst is { } lowest ? (first, lowest) : null;
    }

    private AlarmInfo WarningOf(ShortLow critical, ShortLow worst, in AlarmEvaluationContext ctx)
    {
        var zone = time.LocalTimeZone;
        var lw = critical.Low;
        // Whole minutes, as the text reads: a figure that moved by the second
        // would make the alarm a changed one on every tick.
        int minutesToLw = (int)Math.Round((lw.TimeUtc - ctx.Now).TotalMinutes);
        string when = minutesToLw < 60 ? $"{minutesToLw}min" : $"{minutesToLw / 60}h{minutesToLw % 60:D2}";
        // Clock time, so the helm can tell which of the night's lows it is.
        string at = Clock(lw.TimeUtc, ctx.Now, zone);
        // The named low is the first at this severity; when a later one
        // is worse, say how much worse so the figure isn't read as the
        // size of the problem.
        var unit = ctx.Units.Depth;
        string worse = worst.Low.TimeUtc != lw.TimeUtc
            ? worst.Clearance <= 0
                ? $"; {unit.Text(-worst.Clearance)}{unit.Symbol} short at LW {Clock(worst.Low.TimeUtc, ctx.Now, zone)}"
                : $"; {unit.Text(worst.Clearance)}{unit.Symbol} at LW {Clock(worst.Low.TimeUtc, ctx.Now, zone)}"
            : "";
        var d = ctx.Data;
        string far = TidePrediction.IsStationFar(d.TideStationDistance)
            ? $" - tide station {TidePrediction.FormatDistance(d.TideStationDistance, ctx.Units)} away, prediction less reliable"
            : "";

        var severity = SeverityOf(critical.Clearance);
        string message = severity == AlarmSeverity.Danger
            ? $"Keel touches bottom at LW {at} in {when} ({unit.Text(-critical.Clearance)}{unit.Symbol} short{worse}){far}"
            : $"Low clearance at LW {at} in {when}: {unit.Text(critical.Clearance)}{unit.Symbol} under keel{worse}{far}";
        return new AlarmInfo(
            RuleId: Id,
            Title: Title,
            Message: message,
            Severity: severity,
            TimeToEventMinutes: minutesToLw);
    }

    /// <summary>The first thing missing for the rule to work, whether or not
    /// the anchor is down. A low beyond the look-ahead is not missing.</summary>
    public static AnchorTideInput MissingInput(NavigationData d, DateTime nowUtc)
    {
        if (d.TideHeightNow is null) return AnchorTideInput.TideHeight;
        if (d.TideHeightLow is not double level || d.TideTimeLow is not DateTime low
            || (low <= nowUtc && !TidePrediction.ForecastUsable(level, low, d.TideForecast, nowUtc)))
        {
            return AnchorTideInput.LowWater;
        }
        if (ClearanceNow(d) is not null) return AnchorTideInput.None;
        return (d.Depth ?? d.DepthLastKnown) is null ? AnchorTideInput.Depth : AnchorTideInput.Draft;
    }

    /// <summary>Water under the keel now, by the depth sources in the order of
    /// <see cref="NavigationData.GroundingDepth"/>: a live one before one that
    /// just went quiet, whose last depth bridges a short gap. Otherwise a
    /// sounder that drops a few pings would end the alarm and sound it
    /// again.</summary>
    private static double? ClearanceNow(NavigationData d)
    {
        double? draft = d.DraftFromSignalK is > 0 and var published ? published : null;
        return d.DepthBelowKeel
            ?? d.Depth - draft
            ?? d.DepthBelowKeelLastKnown
            ?? d.DepthLastKnown - draft;
    }

    /// <summary>Beyond this a bare "08:09" could be today, tomorrow or
    /// the day after; the low gets its weekday.</summary>
    internal const double WeekdayAfterHours = 20.0;

    // Local clock time of a low: "03:12" within WeekdayAfterHours,
    // "Mon 08:09" beyond it.
    internal static string Clock(DateTime utc, DateTime nowUtc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString(
            (utc - nowUtc).TotalHours > WeekdayAfterHours ? "ddd HH:mm" : "HH:mm",
            CultureInfo.InvariantCulture);

    public override void OnDismissed(AlarmInfo dismissed, DateTime at)
    {
        // Latch the dismiss for the low and severity last raised. Cleared
        // in Check() when it gets worse, the low passes or the anchor
        // comes up.
        _dismissed = true;
        _dismissedSeverity = _lastSeverity;
        _dismissedLowUtc = _lastLowUtc;
    }
}
