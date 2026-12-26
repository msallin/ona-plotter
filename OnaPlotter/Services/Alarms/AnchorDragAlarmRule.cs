using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>ANCHOR DRAG: fires when the boat has drifted outside its set
/// anchor radius. The signalk-anchoralarm-plugin computes
/// <c>navigation.anchor.currentRadius</c> from live position against the
/// drop point; this rule raises the client-side alarm when current &gt;
/// max, and measures from the own fix itself while the plugin is silent
/// (<see cref="NavigationData.AnchorDistance"/>). Audible Danger-tier alarm so a helmsman asleep below decks
/// hears it - the anchor HUD's red pill alone isn't enough.
///
/// <para>Hysteresis: to avoid chattering when a gust momentarily nudges
/// the boat onto the ring, the current radius must exceed max by at
/// least <see cref="HysteresisMeters"/> to trip. The alarm clears
/// (auto-clear) once the boat is safely back inside max minus the
/// same band. Both thresholds are tunable constants, not settings -
/// the max radius is already a user input on the plugin side; this
/// just adds a dead-band around it.</para>
///
/// <para>When the server anchor isn't active (no drop point), the rule
/// is dormant. So it is without a distance
/// (<see cref="NavigationData.AnchorDistanceLastKnown"/>): no new alarm, and
/// the manager clears a banner that is up. The latch stays, so the alarm
/// resumes with the next one.</para>
/// </summary>
public sealed class AnchorDragAlarmRule : IAlarmRule
{
    public AlarmRuleId Id => AlarmRuleId.AnchorDrag;
    private const string Title = "ANCHOR DRAG";

    /// <summary>Highest priority after grounding / shallow / tide - a
    /// dragging anchor at night is the same severity class as running
    /// aground.</summary>
    public int Priority => 140;    // between SHALLOW (100) / ANCHOR TIDE (150) - both danger-class

    public bool AutoClear => true;

    /// <summary>Cross-plotter publish path. Receivers derive
    /// Title="ANCHOR" from the <c>navigation.anchor</c> prefix
    /// mapping; the <c>.dragging</c> leaf distinguishes from sibling
    /// anchor.tide so the two can clear independently.</summary>
    public string? GetPublishPath(AlarmInfo alarm) =>
        "notifications.navigation.anchor.dragging";

    /// <summary>Dead-band in metres. The alarm trips when currentRadius
    /// &gt; maxRadius + this, and clears when currentRadius &lt;
    /// maxRadius - this. 2 m is wider than typical GPS jitter on a
    /// swinging bow, narrow enough to catch a real drag within one
    /// boat-length on most cruising boats.</summary>
    public const double HysteresisMeters = 2.0;

    // Whether we're currently inside the alarmed band. Persistent so
    // the clear hysteresis works across ticks.
    private bool _alarmed;

    public AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        var data = ctx.Data;
        if (!data.AnchorActive) { _alarmed = false; return null; }
        // The last known distance rides through a short GPS gap; once it
        // is lost (InstrumentFreshness.LostAfter) a frozen one raises
        // nothing, as that could be a false positive, and the manager
        // clears a banner that is up (AutoClear). POSITION LOST takes over
        // from a lost fix; a live one goes unmeasured only while the server
        // hasn't sent the pin on this connection. _alarmed stays, so the
        // alarm resumes without crossing the upper band again.
        if (data.AnchorMaxRadius is not double max
            || data.AnchorDistanceLastKnown is not double cur)
        {
            // Also the startup race: radius fields not here yet.
            return null;
        }
        if (!double.IsFinite(max) || !double.IsFinite(cur)) return null;

        double upper = max + HysteresisMeters;
        double lower = max - HysteresisMeters;

        if (_alarmed)
        {
            // Clear only once safely back inside the band.
            if (cur < lower) { _alarmed = false; return null; }
            return BuildInfo(cur, max, ctx.Units.Length);
        }

        // Not currently alarmed. Trip when we punch through the upper band.
        if (cur > upper)
        {
            _alarmed = true;
            return BuildInfo(cur, max, ctx.Units.Length);
        }
        return null;
    }

    private AlarmInfo BuildInfo(double cur, double max, Unit unit) => new(
        RuleId: Id,
        Title: Title,
        Message: $"Dragging: {unit.Text(cur, 0)}{unit.Symbol} / {unit.Text(max, 0)}{unit.Symbol} radius",
        Severity: AlarmSeverity.Danger,
        TimeToEventMinutes: 0);
}
