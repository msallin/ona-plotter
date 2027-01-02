using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Services;

/// <summary>
/// Evaluates every <see cref="IAlarmRule"/> about once a second, ranks what
/// they raise and keeps the stack of alarms that stand, with what the helm
/// muted. The snoozes are in <see cref="SnoozeLedger"/>, the quiet time after a
/// dismiss in <see cref="DismissCooldowns"/>. A singleton that
/// <see cref="AlarmEvaluationDriver"/> drives.
/// </summary>
public sealed class AlarmManager : IAlarmManager
{
    /// <summary>Shortest time between two evaluations, however often the data
    /// changes.</summary>
    public const int EvaluationIntervalMs = 1_000;

    /// <summary>Snooze duration when
    /// <see cref="Settings.IAlarmThresholds.SnoozeDurationMinutes"/> is not
    /// positive.</summary>
    public const int SnoozeMinutes = 10;

    /// <summary>How long a dismissed alarm stays away
    /// (<see cref="DismissCooldowns"/>), unless its rule sees to that
    /// (<see cref="IAlarmRule.HoldsBackDismissed"/>): long enough to act or
    /// call on VHF, short enough that a threat that stays asserts itself
    /// again.</summary>
    public const int DismissCooldownSeconds = 30;

    /// <summary>The same for CPA. The helm has judged the meeting, and the
    /// boat stays near for minutes more.</summary>
    public const int CpaDismissCooldownSeconds = 15 * 60;

    /// <summary>How many alarms <see cref="ActiveAlarms"/> shows, so that the
    /// banner can't bury the chart. The others stand all the same
    /// (<see cref="AllActiveAlarms"/>). Life-safety alarms never take all of
    /// them while another Danger stands: the highest of those has the last
    /// place. The beacons of one raft can't be muted or snoozed, and would
    /// hide a SHALLOW for as long as they send.</summary>
    public const int MaxActiveAlarms = 3;

    /// <summary>Silent CPA warning rows (<see cref="IsSilentCpaWarning"/>)
    /// shown on top of <see cref="MaxActiveAlarms"/>: they don't take a
    /// slot from an alarm that sounds or another rule's warning, and are
    /// capped on their own so a busy fairway can't bury the viewport.</summary>
    public const int MaxSilentCpaWarnings = 3;

    /// <summary>A CPA warning that doesn't sound (the default for the
    /// local warning band, or a visual-only server warning).</summary>
    public static bool IsSilentCpaWarning(AlarmInfo a)
        => a.RuleId.IsCpa() && a.Severity == AlarmSeverity.Warn && !a.Audible;

    /// <summary>How many alarms <see cref="DismissedHistory"/> keeps.</summary>
    public const int MaxDismissedHistory = 20;

    private readonly IReadOnlyList<IAlarmRule> _rules;
    private readonly SnoozeLedger _snoozes;
    // Handed to every evaluation, made once.
    private readonly Func<string, bool> _isSnoozed;
    private readonly Func<string, bool> _sharesSnoozedPath;
    private readonly DismissCooldowns _cooldowns = new();
    private readonly TimeProvider _time;
    private readonly ILogger<AlarmManager> _logger;
    private readonly IAppSettings _settings;
    private readonly IUnitPreferences _units;
    private bool _initialized;

    // The alarms that stand, with the rule that raised each.
    private readonly Dictionary<AlarmKey, ActiveEntry> _active = [];

    // What fired in the current evaluation; a field to be reused.
    private readonly Dictionary<AlarmKey, (AlarmInfo info, IAlarmRule rule)> _thisTick = new();

    // Rules whose last evaluation threw.
    private readonly HashSet<IAlarmRule> _failingRules = [];

    // Views of _active for its readers, dropped at every change of it
    // (InvalidateActiveCache).
    private ActiveEntry[]? _sortedEntriesCache;
    private IReadOnlyList<AlarmInfo>? _activeAlarmsCache;
    private IReadOnlyList<AlarmInfo>? _allActiveAlarmsCache;

    private readonly List<DismissedAlarm> _history = [];

    private DateTime _lastEvaluation = DateTime.MinValue;
    private AlarmInfo? _lastSounding;

    // Alarms the helm muted, with the severity they were muted at, keyed
    // by MuteKey. The entry lives exactly as long as the alarm stays
    // active; an escalation drops it so the worse condition sounds again.
    private readonly Dictionary<AlarmKey, AlarmSeverity> _muted = [];

    /// <inheritdoc/>
    public IReadOnlyList<AlarmInfo> ActiveAlarms
    {
        get
        {
            if (_activeAlarmsCache is not null) return _activeAlarmsCache;
            var sorted = SortedEntries();
            var result = new List<AlarmInfo>(sorted.Length);
            int counted = 0, silent = 0;
            for (int i = 0; i < sorted.Length; i++)
            {
                var info = sorted[i].Info;
                if (IsSilentCpaWarning(info))
                {
                    if (silent++ < MaxSilentCpaWarnings) result.Add(info);
                }
                else if (++counted < MaxActiveAlarms) result.Add(info);
                else if (counted == MaxActiveAlarms) result.Add(ForTheLastSlot(sorted, i));
            }
            return _activeAlarmsCache = result.ToArray();
        }
    }

    /// <summary>The alarm at <paramref name="index"/>, or, where that is one
    /// of life safety, the highest other Danger below it. The order of the
    /// stack has such a Danger only while life safety fills the slots
    /// before.</summary>
    private static AlarmInfo ForTheLastSlot(ActiveEntry[] sorted, int index)
    {
        var next = sorted[index].Info;
        if (!next.IsLifeSafety) return next;
        for (int i = index + 1; i < sorted.Length; i++)
        {
            var below = sorted[i].Info;
            if (below.Severity == AlarmSeverity.Danger && !below.IsLifeSafety) return below;
        }
        return next;
    }

    /// <inheritdoc/>
    public IReadOnlyList<AlarmInfo> AllActiveAlarms
    {
        get
        {
            if (_allActiveAlarmsCache is not null) return _allActiveAlarmsCache;
            var sorted = SortedEntries();
            var result = new AlarmInfo[sorted.Length];
            for (int i = 0; i < sorted.Length; i++) result[i] = sorted[i].Info;
            return _allActiveAlarmsCache = result;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<(AlarmInfo Info, IAlarmRule Rule)> AllActiveEntries
    {
        get
        {
            var sorted = SortedEntries();
            var result = new (AlarmInfo, IAlarmRule)[sorted.Length];
            for (int i = 0; i < sorted.Length; i++) result[i] = (sorted[i].Info, sorted[i].Rule);
            return result;
        }
    }

    /// <summary>The stack in its order. The most severe come first, among
    /// them those of life safety: a server's MOB or fire knows no time to the
    /// event, and must not sink below a CPA that does. Then the soonest; an
    /// alarm without a time comes after those that have one.</summary>
    private ActiveEntry[] SortedEntries()
    {
        if (_sortedEntriesCache is not null) return _sortedEntriesCache;
        int n = _active.Count;
        if (n == 0) return _sortedEntriesCache = [];
        var arr = new ActiveEntry[n];
        int i = 0;
        foreach (var v in _active.Values) arr[i++] = v;
        Array.Sort(arr, static (a, b) =>
        {
            int s = b.Info.Severity.CompareTo(a.Info.Severity);
            if (s != 0) return s;
            int l = b.Info.IsLifeSafety.CompareTo(a.Info.IsLifeSafety);
            if (l != 0) return l;
            double aTte = a.Info.TimeToEventMinutes ?? double.MaxValue;
            double bTte = b.Info.TimeToEventMinutes ?? double.MaxValue;
            int t = aTte.CompareTo(bTte);
            if (t != 0) return t;
            return a.Rule.Priority.CompareTo(b.Rule.Priority);
        });
        return _sortedEntriesCache = arr;
    }

    private void InvalidateActiveCache()
    {
        _activeAlarmsCache = null;
        _allActiveAlarmsCache = null;
        _sortedEntriesCache = null;
    }

    public int HiddenAlarmsCount => Math.Max(0, _active.Count - ActiveAlarms.Count);

    /// <inheritdoc/>
    public int SnoozeVersion => _snoozes.SnoozeVersion;

    /// <inheritdoc/>
    public DateTime? SnoozedUntil(string targetKey) => _snoozes.SnoozedUntil(targetKey);

    /// <inheritdoc/>
    public bool IsSnoozed(string targetKey) => _snoozes.IsSnoozed(targetKey);

    public IReadOnlyList<SnoozedTarget> SnoozedTargets => _snoozes.SnoozedTargets;

    /// <inheritdoc/>
    public int DismissVersion => _cooldowns.CpaVersion;

    /// <inheritdoc/>
    public bool IsCpaDismissed(string targetKey)
    {
        // A dismiss covers the CPA family with one cooldown, so any of its
        // keys answers for the boat.
        if (!_cooldowns.Covers(new AlarmKey(AlarmRuleId.Cpa, targetKey), AlarmSeverity.Danger,
            isLifeSafety: false, UtcNow())) return false;
        foreach (var id in AlarmRuleId.Cpa.CooldownFamily())
        {
            if (_active.TryGetValue(new AlarmKey(id, targetKey), out var standing)
                && standing.Info.Severity == AlarmSeverity.Danger) return false;
        }
        return true;
    }

    /// <inheritdoc/>
    public bool IsWaitingToRearm(AlarmRuleId id)
    {
        foreach (var rule in _rules)
        {
            if (rule.Id == id && rule.IsWaitingToRearm) return true;
        }
        return false;
    }

    public IReadOnlyList<DismissedAlarm> DismissedHistory => _history.AsReadOnly();

    public int SnoozeDurationMinutes =>
        _settings.SnoozeDurationMinutes > 0 ? _settings.SnoozeDurationMinutes : SnoozeMinutes;

    private IReadOnlyList<AlarmRuleId>? _ruleIdsCache;
    public IReadOnlyList<AlarmRuleId> RegisteredRuleIds =>
        _ruleIdsCache ??= _rules.Select(r => r.Id).ToArray();

    public event Action<AlarmInfo?>? OnAlarmChanged;
    public event Action? OnAlarmsChanged;

    public AlarmManager(IEnumerable<IAlarmRule> rules, IKeyValueStore kv, IAppSettings settings,
        IUnitPreferences units, TimeProvider time, ILogger<AlarmManager> logger)
    {
        _rules = rules.OrderBy(r => r.Priority).ToList();
        _time = time;
        _snoozes = new SnoozeLedger(kv, time, logger);
        _isSnoozed = _snoozes.IsSnoozed;
        _sharesSnoozedPath = _snoozes.SharesSnoozedPath;
        _settings = settings;
        _units = units;
        _logger = logger;
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        if (await _snoozes.LoadAsync()) Raise(OnAlarmsChanged, static h => h(), nameof(OnAlarmsChanged));
    }

    public void Evaluate(NavigationData data, Func<IReadOnlyCollection<AisVessel>> vesselsProvider)
    {
        var now = UtcNow();
        // A negative gap means the wall clock stepped back (NTP or GPS
        // correcting a bad RTC). Treating it as "too soon" would skip
        // every evaluation until the clock caught up, possibly an hour.
        var sinceLast = now - _lastEvaluation;
        if (sinceLast >= TimeSpan.Zero && sinceLast.TotalMilliseconds < EvaluationIntervalMs) return;
        if (sinceLast < TimeSpan.Zero)
        {
            _cooldowns.MoveBy(sinceLast);
            _snoozes.MoveBy(sinceLast);
        }
        _lastEvaluation = now;
        var vessels = vesselsProvider();

        _snoozes.Sweep(now);
        _cooldowns.Sweep(now);

        var ctx = new AlarmEvaluationContext(data, vessels, _settings, now, _isSnoozed)
        {
            Units = _units.Current,
            SharesSnoozedPath = _sharesSnoozedPath,
        };
        var disabledRules = _settings.DisabledAlarmRules;
        CollectHits(ctx, disabledRules);
        KeepOneCpaPerTargetWithOtherServer();
        bool hasDropped = DropGone(disabledRules, now);
        bool hasMerged = Merge(now);
        ReleaseCpaMutesWithoutAlarm();
        if (hasDropped || hasMerged) FireAlarmsChanged();
    }

    /// <summary>Asks every rule for its alarms, so that a depth warning does
    /// not hide a closing ferry; the stack ranks them. A rule the helm has
    /// switched off is not asked, and keeps its state until it is switched on
    /// again.</summary>
    private void CollectHits(in AlarmEvaluationContext ctx, IReadOnlySet<string> disabledRules)
    {
        _thisTick.Clear();
        foreach (var rule in _rules)
        {
            if (!rule.Id.IsDisabledIn(disabledRules)) CollectAlarms(rule, ctx, disabledRules);
        }
    }

    /// <summary>Takes away the alarms whose rule was switched off, and those
    /// that did not fire this tick. The latter stay when the rule latches
    /// (WIND SHIFT), until the helm dismisses them, and when it failed: it has
    /// not said that they are over. True when any went.</summary>
    private bool DropGone(IReadOnlySet<string> disabledRules, DateTime now)
    {
        bool hasDropped = false;
        foreach (var (key, (info, rule)) in _active)
        {
            bool isDisabled = rule.Id.IsDisabledIn(disabledRules) || key.RuleId.IsDisabledIn(disabledRules);
            bool isOver = !_thisTick.ContainsKey(key) && rule.AutoClear && !_failingRules.Contains(rule);
            if (!isDisabled && !isOver) continue;
            LogHistory(info, now, DismissReason.AutoCleared);
            _active.Remove(key);
            // A CPA mute is the boat's, not this banner's: it goes once no
            // banner of the boat is left (ReleaseCpaMutesWithoutAlarm).
            if (!key.RuleId.IsCpa()) _muted.Remove(key);
            hasDropped = true;
        }
        if (hasDropped) InvalidateActiveCache();
        return hasDropped;
    }

    /// <summary>Puts this tick's alarms on the stack: a new one unless the helm
    /// dismissed it a moment ago, a standing one with its new severity and
    /// message. True when the stack changed.</summary>
    private bool Merge(DateTime now)
    {
        bool hasChanged = false;
        foreach (var (key, (raw, rule)) in _thisTick)
        {
            var info = ApplyMute(key, raw);
            if (_active.TryGetValue(key, out var standing))
            {
                if (standing.Info == info) continue;
            }
            else if (_cooldowns.Covers(info, now)) continue;
            _active[key] = new ActiveEntry(info, rule);
            hasChanged = true;
        }
        if (hasChanged) InvalidateActiveCache();
        return hasChanged;
    }

    /// <summary>Adds the alarms of one rule to this tick's. A rule that
    /// throws keeps no other from being evaluated; what it told before it
    /// failed counts.</summary>
    private void CollectAlarms(IAlarmRule rule, in AlarmEvaluationContext ctx, IReadOnlySet<string> disabledRules)
    {
        try
        {
            foreach (var alarm in rule.CheckMany(ctx))
            {
                // Per-alarm check as well: the server-notification
                // bridge emits alarms carrying a local rule's id (e.g.
                // a course-provider arrival is APPROACH), and the
                // helm's APPROACH toggle must silence both sources.
                if (alarm.RuleId.IsDisabledIn(disabledRules)) continue;
                _thisTick[alarm.Key] = (alarm, rule);
            }
            _failingRules.Remove(rule);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Once, not every second for as long as it fails.
            if (_failingRules.Add(rule))
                _logger.LogError(ex, "[alarm.rule] {Rule} failed; its alarms stay as they are until it works again", rule.Id);
        }
    }

    /// <inheritdoc/>
    public void Clear(AlarmInfo alarm)
    {
        var key = alarm.Key;
        if (!_active.Remove(key, out var removed)) return;
        _muted.Remove(MuteKey(key));
        InvalidateActiveCache();
        LogHistory(removed.Info, UtcNow(), DismissReason.AutoCleared);
        FireAlarmsChanged();
    }

    public Task DismissAsync(AlarmInfo alarm)
    {
        var key = alarm.Key;
        if (!_active.Remove(key, out var removed)) return Task.CompletedTask;
        _muted.Remove(MuteKey(key));
        InvalidateActiveCache();
        var now = UtcNow();
        LogHistory(removed.Info, now, DismissReason.UserDismissed);
        if (!removed.Rule.HoldsBackDismissed) _cooldowns.Record(removed.Info, now);
        removed.Rule.OnDismissed(removed.Info, now);
        FireAlarmsChanged();
        // Cross-plotter ack via the per-alarm acknowledger handle, which
        // keeps the manager transport-neutral. Not awaited: the local
        // dismiss already happened, and a network blip must not roll the UI
        // back. The acknowledger owns its own logging and retries, and the
        // next delta tick reconciles the state if the ack did not arrive.
        if (removed.Info.Acknowledger is { CanAcknowledge: true } ack)
            _ = ack.AcknowledgeAsync();
        return Task.CompletedTask;
    }

    public Task MuteAsync(AlarmInfo alarm)
    {
        var key = alarm.Key;
        // Re-check against the live entry rather than the caller's
        // snapshot: a banner rendered a tick ago may show Mute on an
        // alarm that has since escalated to an emergency or cleared.
        if (!_active.TryGetValue(key, out var entry) || !entry.Info.CanMute)
            return Task.CompletedTask;
        _muted[MuteKey(key)] = entry.Info.Severity;
        _active[key] = entry with { Info = entry.Info with { Audible = false } };
        InvalidateActiveCache();
        FireAlarmsChanged();
        // Sync to other plotters after the local klaxon has stopped, so
        // a slow server never delays the silence the helm asked for.
        if (entry.Info.Acknowledger is { CanSilence: true } ack)
        {
            _ = ack.SilenceAsync();
        }
        return Task.CompletedTask;
    }

    /// <summary>Applies the helm's mute to a freshly evaluated alarm. A
    /// rule rebuilds its alarm every tick with <c>Audible</c> set from its
    /// own view (true for every local rule), so without this the mute
    /// would last one tick. An escalation since the mute lifts it.</summary>
    private AlarmInfo ApplyMute(AlarmKey key, AlarmInfo info)
    {
        if (!_muted.TryGetValue(MuteKey(key), out var mutedAt)) return info;
        // An alarm that may not be muted (an emergency) sounds whatever
        // was muted before on its boat, and ends that mute.
        if (!info.Muteable || info.Severity > mutedAt)
        {
            _muted.Remove(MuteKey(key));
            return info;
        }
        return info with { Audible = false };
    }

    public Task SnoozeAsync(AlarmInfo alarm)
    {
        // Life-safety alarms refuse snooze even if asked. The live entry
        // decides: the banner the helm tapped may be from before the alarm
        // became an emergency.
        if (_active.TryGetValue(alarm.Key, out var live)) alarm = live.Info;
        if (!alarm.Snoozeable) return Task.CompletedTask;
        if (alarm.TargetKey is null) return Task.CompletedTask;
        var now = UtcNow();
        var label = alarm.TargetLabel ?? alarm.TargetKey;
        _snoozes.Add(new SnoozedTarget(alarm.TargetKey, label, now.AddMinutes(SnoozeDurationMinutes)));

        // Remove every active alarm referring to this target, not just the
        // snoozed one, but for an emergency on the same boat.
        foreach (var (key, (info, _)) in _active)
        {
            if (key.TargetKey != alarm.TargetKey || info.IsLifeSafety) continue;
            LogHistory(info, now, DismissReason.UserSnoozed);
            _active.Remove(key);
            _muted.Remove(MuteKey(key));
        }
        InvalidateActiveCache();

        // The snooze takes their place: once it ends, or the helm ends it,
        // the alarm may sound.
        _cooldowns.RemoveTarget(alarm.TargetKey);

        FireAlarmsChanged();
        return _snoozes.SaveAsync();
    }

    public Task UnsnoozeAsync(string targetKey)
    {
        if (!_snoozes.Remove(targetKey)) return Task.CompletedTask;
        FireAlarmsChanged();
        return _snoozes.SaveAsync();
    }

    private void LogHistory(AlarmInfo info, DateTime at, DismissReason reason)
    {
        _history.Insert(0, new DismissedAlarm(info, at, reason));
        if (_history.Count > MaxDismissedHistory)
            _history.RemoveAt(_history.Count - 1);
    }

    // One by one: a listener that throws must not keep the news from the
    // others, nor the klaxon from starting.
    private void Raise<TDelegate>(TDelegate? handlers, Action<TDelegate> call, string name) where TDelegate : Delegate
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { call(handler); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogError(ex, "[alarm] a listener of {Event} failed", name);
            }
        }
    }

    private void FireAlarmsChanged()
    {
        Raise(OnAlarmsChanged, static h => h(), nameof(OnAlarmsChanged));

        // The audio follows the highest-ranked alarm that is still
        // audible, so muting the top alarm lets a lower one sound
        // instead of silencing everything. Audio-relevant change = that
        // alarm's identity (RuleId + TargetKey) or severity moved.
        // Message-only updates (live CPA distance / TCPA every tick)
        // reach the banner through OnAlarmsChanged above and must not
        // restart the audio cadence.
        AlarmInfo? sounding = null;
        foreach (var a in AllActiveAlarms)
        {
            if (!a.Audible) continue;
            sounding = a;
            break;
        }
        // No alarm on either side has no rule, target or severity, so one that
        // came or went differs too.
        bool changed = _lastSounding?.RuleId != sounding?.RuleId
            || _lastSounding?.TargetKey != sounding?.TargetKey
            || _lastSounding?.Severity != sounding?.Severity;

        if (changed)
        {
            _lastSounding = sounding;
            Raise(OnAlarmChanged, h => h(sounding), nameof(OnAlarmChanged));
        }
    }

    /// <summary>
    /// One CPA banner per boat when another server plugin (SK Derived
    /// Data) alarms on a boat this plotter's CPA rule or the Collision
    /// Alerts plugin alarms on too: the more severe one stays. On a tie the
    /// one that may not be muted (an emergency) wins, then the one already
    /// showing stays, so the banner (and this plotter's
    /// publication of its own CPA alarm) doesn't flip with every change of
    /// the other plugin's level; between two new ones the Collision Alerts
    /// plugin's, then the other plugin's (a dismiss of a server alarm
    /// reaches every plotter), then this plotter's. The dismiss cooldown,
    /// the snooze and the mute (<see cref="MuteKey"/>) cover the whole CPA
    /// family for the boat, so the one left out stays down with the one
    /// shown.
    /// </summary>
    private void KeepOneCpaPerTargetWithOtherServer()
    {
        foreach (var (key, (info, _)) in _thisTick)
        {
            if (key.RuleId != AlarmRuleId.OtherServerCpa) continue;
            foreach (var siblingId in (ReadOnlySpan<AlarmRuleId>)[AlarmRuleId.CollisionAlerts, AlarmRuleId.Cpa])
            {
                var siblingKey = new AlarmKey(siblingId, key.TargetKey);
                if (!_thisTick.TryGetValue(siblingKey, out var sibling)) continue;
                bool siblingWins;
                if (sibling.info.Severity != info.Severity)
                    siblingWins = sibling.info.Severity > info.Severity;
                else if (sibling.info.Muteable != info.Muteable)
                    siblingWins = !sibling.info.Muteable;
                else if (_active.ContainsKey(siblingKey) != _active.ContainsKey(key))
                    siblingWins = _active.ContainsKey(siblingKey);
                else
                    siblingWins = siblingId == AlarmRuleId.CollisionAlerts;
                _thisTick.Remove(siblingWins ? key : siblingKey);
            }
        }
    }

    /// <summary>Key the helm's mute is held under: one per boat for the
    /// CPA family (the one-banner collapse may hand the boat's banner to
    /// another source, which must stay muted), the alarm's own key for
    /// everything else.</summary>
    private static AlarmKey MuteKey(AlarmKey key)
        => key.RuleId.IsCpa() ? new AlarmKey(AlarmRuleId.Cpa, key.TargetKey) : key;

    /// <summary>Drops the CPA mute of every boat no CPA source shows on any
    /// more, however its last banner went (cleared, refused by a dismiss
    /// cooldown after a hand-over, switched off), so a later encounter with
    /// the boat sounds.</summary>
    private void ReleaseCpaMutesWithoutAlarm()
    {
        foreach (var muteKey in _muted.Keys)
        {
            if (muteKey.RuleId == AlarmRuleId.Cpa && !IsCpaShowing(muteKey.TargetKey)) _muted.Remove(muteKey);
        }
    }

    private bool IsCpaShowing(string? targetKey)
    {
        foreach (var id in AlarmRuleId.Cpa.CooldownFamily())
        {
            if (_active.ContainsKey(new AlarmKey(id, targetKey))) return true;
        }
        return false;
    }

    private readonly record struct ActiveEntry(AlarmInfo Info, IAlarmRule Rule);
}
