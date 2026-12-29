using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>CPA: one banner per AIS target that
/// <see cref="ICpaThreatEvaluator"/> puts in the warning or alarm band.
/// The alarm band sounds; the warning band shows silently unless the helm
/// turned its sound on.
/// Buddies and snoozed targets are exempt. Targets the server's Collision
/// Alerts plugin currently covers (<see cref="ICollisionAlertSource.CoversTarget"/>)
/// are left to its alarms. Each banner auto-clears once its target leaves
/// both bands.</summary>
public sealed class CpaAlarmRule : IAlarmRule
{
    public AlarmRuleId Id => AlarmRuleId.Cpa;
    private const string Title = "CPA";

    public int Priority => 200;    // between grounding and wind shift
    public bool AutoClear => true;

    /// <summary>Per-target collision path. The bridge rule on every
    /// other plotter derives Title="COLLISION" from the
    /// <c>security.collision.*</c> prefix mapping. The vessel-context
    /// suffix is sanitised so an AIS-supplied URN can't smuggle path
    /// hierarchy past the <c>notifications.security.collision.</c>
    /// namespace (PARA-002).</summary>
    /// <remarks>Only the alarm band is published: the warning band is this
    /// plotter's quiet heads-up, and every other plotter judges the same
    /// boats with its own CPA rule.</remarks>
    public string? GetPublishPath(AlarmInfo alarm)
    {
        if (string.IsNullOrEmpty(alarm.TargetKey) || alarm.Severity != AlarmSeverity.Danger) return null;
        return SanitisePerTargetPath(PublishPathPrefix, alarm.TargetKey);
    }

    /// <summary>Namespace of the per-target paths this rule publishes.</summary>
    internal const string PublishPathPrefix = "notifications.security.collision";

    /// <summary>Strips the <c>vessels.</c> prefix from a SK context and replaces every
    /// non-path-safe character with '_' so the resulting suffix can't
    /// extend the path hierarchy (an AIS URN with a stray '.' would
    /// otherwise let an attacker collide with another notification).
    /// Single string allocation via <see cref="string.Create{TState}(int, TState, System.Buffers.SpanAction{char, TState})"/>
    /// since the output length is known up front. Also used by
    /// <see cref="ServerNotificationsAlarmRule"/> to recognise another
    /// plotter's publication for a target.
    /// <code>
    /// vessels.urn:mrn:imo:mmsi:211234567 -> notifications.security.collision.urn_mrn_imo_mmsi_211234567
    /// radar.nav1034A.17                  -> notifications.security.collision.radar_nav1034A_17
    /// </code></summary>
    internal static string SanitisePerTargetPath(string prefix, string targetKey)
    {
        ReadOnlySpan<char> suffix = targetKey.StartsWith("vessels.", StringComparison.Ordinal)
            ? targetKey.AsSpan("vessels.".Length)
            : targetKey.AsSpan();
        // prefix + '.' + sanitised suffix - exact length known up front.
        int totalLen = prefix.Length + 1 + suffix.Length;
        return string.Create(totalLen, (prefix, targetKey, suffix.Length, suffixStart: targetKey.Length - suffix.Length),
            static (span, state) =>
            {
                var (p, k, suffixLen, suffixStart) = state;
                p.AsSpan().CopyTo(span);
                span[p.Length] = '.';
                var dest = span[(p.Length + 1)..];
                var src = k.AsSpan(suffixStart, suffixLen);
                for (int i = 0; i < src.Length; i++)
                {
                    char c = src[i];
                    dest[i] = (char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-') ? c : '_';
                }
            });
    }

    // Shared moored-vessel tracker. Registered as a singleton so the
    // alarm rule, the evaluator and the harbour filter agree on dwell
    // counters; the rule only runs its cleanup.
    private readonly IMooredVesselTracker _moored;

    // The one CPA classifier, shared with the chart chip and the vessel
    // list so they never disagree on a target.
    private readonly ICpaThreatEvaluator _evaluator;

    // Targets the server's Collision Alerts plugin is judging are left to
    // its alarms (CollisionAlertsAlarmRule); see ICollisionAlertSource.
    private readonly ICollisionAlertSource _serverSource;

    public CpaAlarmRule(IMooredVesselTracker moored, ICpaThreatEvaluator evaluator,
        ICollisionAlertSource serverSource)
    {
        _moored = moored;
        _evaluator = evaluator;
        _serverSource = serverSource;
    }

    /// <summary>Most imminent qualifying target (lowest TCPA), or null.
    /// The manager uses <see cref="CheckMany"/>; this single-result view
    /// exists for the <see cref="IAlarmRule"/> contract.</summary>
    public AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        AlarmInfo? best = null;
        foreach (var a in CheckMany(ctx))
        {
            if (best is null || a.Severity > best.Severity
                || (a.Severity == best.Severity && a.TimeToEventMinutes < best.TimeToEventMinutes))
                best = a;
        }
        return best;
    }

    /// <summary>One alarm per qualifying target. Each carries its own
    /// TargetKey and TCPA so the manager's (severity, TTI, priority)
    /// ordering surfaces the most imminent threat and a dismiss or
    /// snooze applies to that target alone.</summary>
    public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx)
    {
        // Harbor mode bundle: while the helm is entering / leaving a
        // busy harbour, every other vessel is a "near miss" so the
        // klaxon would fire continuously and the helm would silence
        // it - defeating the alarm. Suppressing the rule entirely
        // (the chart chip follows) lets the helm focus on the chart +
        // immediate obstacles. Reset to false on every page reload so a
        // forgotten Harbor mode never silently rides into open water.
        if (ctx.Settings.HarborMode) yield break;

        var data = ctx.Data;
        // A frozen own fix (or own motion) would compare live targets
        // against where the boat was; POSITION LOST tells the helm instead.
        if (data.IsFixOrMotionLost) yield break;
        if (CpaOwnState.From(data, ctx.Settings.CpaZoneSet) is not { } own) yield break;

        // Drop state for vessels that have left AIS range so the
        // dictionaries don't grow without bound over long sessions.
        _moored.Cleanup(ctx.Vessels);
        _evaluator.Cleanup(ctx.Vessels);
        bool warnAudible = ctx.Settings.CpaWarnAudible;

        foreach (var v in ctx.Vessels)
        {
            if (v.IsBuddy) continue;                          // friends, not threats
            // Judge every other target, snoozed or covered too: the chip
            // reads the same evaluator, and its hysteresis must not
            // restart when a snooze ends or the plugin hands a boat back.
            var a = _evaluator.Assess(v, own, ctx.Now);
            if (a.Threat == Cpa.Threat.None || a.Passage is not { } p || a.From is not { } tgt) continue;
            if (ctx.IsSnoozed(v.Context)) continue;
            // The plugin raises this target's alarm itself; a second,
            // differently-tuned alarm on the same boat would only teach
            // the helm to dismiss both.
            if (_serverSource.CoversTarget(v, ctx.Now)) continue;

            // Banner text only for the hits: on a 200-vessel harbour the
            // helm typically has 1-3, so the COLREGS classification runs
            // lazily.
            string name = v.Name ?? v.Mmsi ?? "vessel";
            double tcpa = Math.Max(0, p.TcpaMin);
            string suffix = CpaAlarmFormat.ColregsSuffix(
                EncounterColregs.Of(_evaluator, data, ctx.Settings, v, tgt, ctx.Now));
            bool alarm = a.Threat == Cpa.Threat.Alarm;
            yield return new AlarmInfo(
                RuleId: Id,
                Title: Title,
                Message: CpaAlarmFormat.Message(name, p.CpaNm * Format.MetersPerNm, p.TcpaMin, suffix, ctx.Units),
                Severity: alarm ? AlarmSeverity.Danger : AlarmSeverity.Warn,
                TargetKey: v.Context,
                TargetLabel: name,
                TimeToEventMinutes: tcpa,
                Audible: alarm || warnAudible);
        }
    }
}
