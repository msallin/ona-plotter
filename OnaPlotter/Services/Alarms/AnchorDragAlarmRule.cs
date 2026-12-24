using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>ANCHOR DRAG: fires when the boat has drifted outside its set
/// anchor radius. The signalk-anchoralarm-plugin computes
/// <c>navigation.anchor.currentRadius</c> from live position against the
/// drop point; this rule raises the client-side alarm when current &gt;
/// max. Audible Danger-tier alarm so a helmsman asleep below decks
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
/// is dormant. When depths or position drop out the server's
/// currentRadius freezes; this rule only fires on the LAST value it
/// saw, so a dying sensor stops triggering new alarms. Catching that
/// dying-sensor case is a separate concern, handled by the staleness
/// indicator on the HUD.</para>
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
        // is lost (InstrumentFreshness.LostAfter) a frozen currentRadius
        // neither raises nor clears a drag: raising off stale data would
        // be a false positive, clearing would hide a real drag that
        // coincided with the dropout. POSITION LOST covers the GPS, the
        // connection chip the server, and the HUD marks the reading stale.
        // _alarmed stays: a banner up before the dropout stays up until
        // the manager evicts it.
        if (data.AnchorMaxRadius is not double max
            || data.AnchorCurrentRadiusLastKnown is not double cur)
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
            return BuildInfo(cur, max);
        }

        // Not currently alarmed. Trip when we punch through the upper band.
        if (cur > upper)
        {
            _alarmed = true;
            return BuildInfo(cur, max);
        }
        return null;
    }

    private AlarmInfo BuildInfo(double cur, double max) => new(
        RuleId: Id,
        Title: Title,
        Message: $"Dragging: {cur:F0}m / {max:F0}m radius",
        Severity: AlarmSeverity.Danger,
        TimeToEventMinutes: 0);
}
