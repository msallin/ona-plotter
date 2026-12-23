using OnaPlotter.Models;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Services;

/// <summary>
/// Central alarm engine. Evaluates every registered <see cref="IAlarmRule"/>
/// against the live <see cref="NavigationData"/> + AIS vessel set on a
/// throttled cadence, ranks the resulting <see cref="AlarmInfo"/> set by
/// severity / time-to-event / rule priority, and surfaces the top entry as
/// <see cref="ActiveAlarm"/>. Owns the persistent snooze + dismiss-cooldown
/// state so a quick re-trigger after a helm dismiss doesn't immediately
/// re-fire and a re-mounted page picks up the snooze ledger unchanged.
/// <para>
/// Lifecycle: registered as a singleton in <c>Program.cs</c> and consumed
/// by the alarm-bar UI + every page that drives <see cref="Evaluate"/>.
/// <see cref="OnAlarmChanged"/> fires only when the active alarm's identity
/// or severity changes (record-equality on <see cref="AlarmInfo"/>); idle
/// ticks are free.
/// </para>
/// <para>Threading: Blazor WASM is single-threaded; all mutation runs on
/// the renderer's synchronisation context. The snooze map is persisted
/// via <see cref="IKeyValueStore"/> at every change so a reload mid-snooze
/// is consistent.</para>
/// </summary>
public sealed class AlarmManager : IAlarmManager
{
    /// <summary>Minimum wall-clock gap between evaluations, to avoid churning
    /// on high-rate SignalK deltas.</summary>
    public const int EvaluationIntervalMs = 1_000;

    /// <summary>Fallback snooze duration used when the user's
    /// <see cref="IAppSettings.SnoozeDurationMinutes"/> is not positive.
    /// The setting lets the helm pick a shorter / longer snooze to match
    /// the passage style - loitering fishing fleet vs. a distant freighter.</summary>
    public const int SnoozeMinutes = 10;

    /// <summary>After a dismiss, suppress re-firing the same (rule, target)
    /// for this many seconds unless the severity escalates. Sized at 30s so
    /// a persistent threat re-asserts soon enough to matter, but the helm
    /// gets a chance to process / act / call on VHF without mashing dismiss
    /// seven times (which is what the CPA-at-0.02nm alarm log showed before
    /// this landed). Escalation (Warning -> Danger) bypasses the cooldown
    /// so we never hide a worsening situation.</summary>
    public const int DismissCooldownSeconds = 30;

    /// <summary>CPA-specific dismiss window. The default 30s is right
    /// for SHALLOW / depth where seconds matter, but for an AIS target
    /// the helm has already evaluated the meeting (called on VHF, made
    /// a deliberate course choice, or judged the geometry safe) and
    /// will be passed by the same ferry / freighter for several
    /// minutes more. Re-firing CPA every 30s in that window is just
    /// noise. 15 min is the request from helms running in the channel
    /// at Zürich where the same boat triggers half a dozen times on
    /// the same encounter. Escalation (Warning -> Danger) still
    /// bypasses, so a meaningfully worse geometry breaks through.</summary>
    public const int CpaDismissCooldownSeconds = 15 * 60;

    /// <summary>Hard cap on the banner stack size. Beyond this a lower-
    /// priority alarm is dropped; it will re-add on the next tick if still
    /// live. Keeps the banner from burying the viewport when everything
    /// goes wrong at once.</summary>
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

    /// <summary>How many dismissed alarms to keep for the history drawer.
    /// Ring buffer, newest first. One screen-page of history is enough for
    /// a post-mortem without inflating memory on long watches.</summary>
    public const int MaxDismissedHistory = 20;

    /// <summary>KV key for the persisted snooze list. Versioned so a
    /// schema change (e.g. adding a per-rule snooze, or switching to a
    /// binary format) can be migrated cleanly.</summary>
    private const string SnoozeStorageKey = "alarmSnoozes.v1";

    private readonly IReadOnlyList<IAlarmRule> _rules;
    private readonly Dictionary<string, SnoozedTarget> _snoozed = [];
    private readonly TimeProvider _time;
    private readonly IKeyValueStore _kv;
    private readonly IAppSettings _settings;
    private bool _initialized;

    // Active alarms keyed by (RuleId, TargetKey) so the same rule firing on
    // a different target counts as a different alarm (two CPA threats, or
    // SHALLOW plus CPA coexisting). Value remembers the originating rule
    // so auto-clear / latch behaviour survives severity/message updates.
    private readonly Dictionary<AlarmKey, ActiveEntry> _active = [];

    // Per-tick scratch dictionary reused across Evaluate calls. Cleared
    // at the top of each call rather than re-allocated; saves one Dict
    // per-tick (~1 Hz) when the typical fill is 0-3 entries.
    private readonly Dictionary<AlarmKey, (AlarmInfo info, IAlarmRule rule)> _thisTick = new();

    // Cached sort of _active. Invalidated on every mutation (Add/Remove/
    // Clear) and re-materialised lazily on read. The ActiveAlarms
    // property is hit from every Blazor render + every delta tick;
    // without this cache the 5-iterator LINQ chain allocates 6-7
    // objects per read at 10+ Hz.
    private IReadOnlyList<AlarmInfo>? _activeAlarmsCache;
    // Cached uncapped variant for cross-plotter publishers and any other
    // downstream that needs the FULL active set (not capped at
    // MaxActiveAlarms like the UI banner). Same invalidation contract as
    // _activeAlarmsCache; populated from the same sorted projection minus
    // the Take().
    private IReadOnlyList<AlarmInfo>? _allActiveAlarmsCache;
    // Paired (info, rule) view of the same uncapped set so publishers
    // can ask each rule for its IAlarmRule.GetPublishPath mapping
    // without reverse-engineering it from the title. Same invalidation.
    private IReadOnlyList<(AlarmInfo Info, IAlarmRule Rule)>? _allActiveEntriesCache;
    // Sorted-entries cache shared across the three public sorted-active
    // readers above. SortedEntries() materialises this once; the
    // per-property caches are then materialised from it in O(N) without
    // re-sorting. Same invalidation contract as the per-property caches.
    private ActiveEntry[]? _sortedEntriesCache;
    private readonly List<DismissedAlarm> _history = [];
    // Per-key cooldown window after a dismiss. Keyed the same as _active
    // so a CPA dismiss on "vessels.a" doesn't silence CPA on "vessels.b".
    // Stores both the expiry instant AND the severity at dismiss time so
    // an escalation (Warn -> Danger) can bypass the window.
    private readonly Dictionary<AlarmKey, DismissCooldown> _dismissCooldown = [];

    private DateTime _lastEvaluation = DateTime.MinValue;
    private AlarmInfo? _lastSounding;

    // Alarms the helm muted, with the severity they were muted at, keyed
    // by MuteKey. The entry lives exactly as long as the alarm stays
    // active; an escalation drops it so the worse condition sounds again.
    private readonly Dictionary<AlarmKey, AlarmSeverity> _muted = [];

    public AlarmInfo? ActiveAlarm => ActiveAlarms.Count > 0 ? ActiveAlarms[0] : null;

    // Ordering:
    //   1. Severity descending (Danger before Warn)
    //   2. Time-to-event ascending (most imminent first); alarms with
    //      no TTI (null) sort last within the tier since a time-aware
    //      threat is more actionable than a latched notification
    //   3. Rule priority ascending as the tie-break
    // Effect: if SHALLOW (TTI=0) and CPA (TCPA=5min) both fire at
    // Danger severity, SHALLOW surfaces first because it's happening
    // now, independent of rule-priority numbers.
    public IReadOnlyList<AlarmInfo> ActiveAlarms
    {
        get
        {
            if (_activeAlarmsCache is not null) return _activeAlarmsCache;
            var sorted = SortedEntries();
            var result = new List<AlarmInfo>(Math.Min(sorted.Length, MaxActiveAlarms + MaxSilentCpaWarnings));
            int counted = 0, silent = 0;
            foreach (var e in sorted)
            {
                if (IsSilentCpaWarning(e.Info))
                {
                    if (silent++ < MaxSilentCpaWarnings) result.Add(e.Info);
                }
                else if (counted++ < MaxActiveAlarms)
                {
                    result.Add(e.Info);
                }
            }
            return _activeAlarmsCache = result.ToArray();
        }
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
            if (_allActiveEntriesCache is not null) return _allActiveEntriesCache;
            var sorted = SortedEntries();
            var result = new (AlarmInfo, IAlarmRule)[sorted.Length];
            for (int i = 0; i < sorted.Length; i++) result[i] = (sorted[i].Info, sorted[i].Rule);
            return _allActiveEntriesCache = result;
        }
    }

    /// <summary>Single-pass sort over <c>_active.Values</c> shared by
    /// every public sorted-active reader. One allocation + one
    /// Array.Sort call per read, where a triple-OrderBy LINQ chain would
    /// cost 3 enumerator-class allocations + a deferred List.
    /// Tie-break order: severity desc, time-to-event asc (null = +infinity), priority
    /// asc. Caller materialises into the per-property shape.</summary>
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
            // Severity is an enum where higher ordinal = more urgent;
            // we want most-urgent first -> compare b vs a.
            int s = b.Info.Severity.CompareTo(a.Info.Severity);
            if (s != 0) return s;
            double aTte = a.Info.TimeToEventMinutes ?? double.MaxValue;
            double bTte = b.Info.TimeToEventMinutes ?? double.MaxValue;
            int t = aTte.CompareTo(bTte);
            if (t != 0) return t;
            return a.Rule.Priority.CompareTo(b.Rule.Priority);
        });
        return _sortedEntriesCache = arr;
    }

    /// <summary>Invalidate the sorted caches on every _active mutation.
    /// Called from Add/Remove/Clear call-sites below.</summary>
    private void InvalidateActiveCache()
    {
        _activeAlarmsCache = null;
        _allActiveAlarmsCache = null;
        _allActiveEntriesCache = null;
        _sortedEntriesCache = null;
    }

    public int HiddenAlarmsCount => Math.Max(0, _active.Count - ActiveAlarms.Count);

    /// <inheritdoc/>
    public int SnoozeVersion { get; private set; }

    /// <inheritdoc/>
    public DateTime? SnoozedUntil(string targetKey)
        => IsSnoozed(targetKey) ? _snoozed[targetKey].ExpiresAt : null;

    public IReadOnlyList<SnoozedTarget> SnoozedTargets
    {
        get
        {
            // HUD reads this every render. The typical case is empty
            // or 1-3 entries; LINQ would still allocate enumerator +
            // List even for size 0. Manual path: early-return on
            // empty, copy + Array.Sort otherwise (in-place, single
            // allocation sized exactly to the entry count).
            int n = _snoozed.Count;
            if (n == 0) return [];
            var arr = new SnoozedTarget[n];
            int i = 0;
            foreach (var v in _snoozed.Values) arr[i++] = v;
            Array.Sort(arr, static (a, b) => a.ExpiresAt.CompareTo(b.ExpiresAt));
            return arr;
        }
    }

    /// <summary>
    /// Rules that are currently in a post-dismiss rearm window.
    /// Surfaces as small chips in the UI so the helm can see why a
    /// just-dismissed alarm isn't firing again right now. Currently
    /// only SHALLOW reports here; extensibility via IAlarmRule.
    /// GetRearmStatus so future rules (e.g. wind-shift cooldown) can
    /// contribute without changing this signature.
    /// </summary>
    public IReadOnlyList<AlarmRearmInfo> RearmStatuses(DateTime now)
    {
        // HUD reads this every render. Today only SHALLOW returns
        // a non-null status, so the typical result is 0 entries -
        // the LINQ chain would still allocate two enumerators + a
        // List for the empty case. Lazy-allocate the result list
        // on the first hit; null + a small List<>(2) is much
        // cheaper than three enumerators per render.
        List<AlarmRearmInfo>? results = null;
        foreach (var r in _rules)
        {
            var status = r.GetRearmStatus(now);
            if (status is { } s)
            {
                (results ??= new List<AlarmRearmInfo>(2)).Add(s);
            }
        }
        return results ?? (IReadOnlyList<AlarmRearmInfo>)[];
    }

    public IReadOnlyList<DismissedAlarm> DismissedHistory => _history.AsReadOnly();

    public int SnoozeDurationMinutes =>
        // User-configurable via IAppSettings. A non-positive value falls
        // back to the 10-min default: zero would snooze forever.
        _settings.SnoozeDurationMinutes > 0 ? _settings.SnoozeDurationMinutes : SnoozeMinutes;

    private IReadOnlyList<AlarmRuleId>? _ruleIdsCache;
    public IReadOnlyList<AlarmRuleId> RegisteredRuleIds =>
        // _rules is set once in the ctor (sorted by Priority) and
        // never mutated, so cache the id projection on first read.
        // Settings -> Alarms reads this on every render of the panel.
        _ruleIdsCache ??= _rules.Select(r => r.Id).ToArray();

    public event Action<AlarmInfo?>? OnAlarmChanged;
    public event Action? OnAlarmsChanged;

    // The manager is transport-neutral: cross-plotter ack goes through the
    // per-alarm IAlarmAcknowledger handle the bridge rule attaches to
    // AlarmInfo, not through a SignalK API held here.
    public AlarmManager(IEnumerable<IAlarmRule> rules, IKeyValueStore kv, IAppSettings settings,
        TimeProvider time)
    {
        _rules = rules.OrderBy(r => r.Priority).ToList();
        _time = time;
        _kv = kv;
        _settings = settings;
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            var raw = await _kv.GetAsync(SnoozeStorageKey);
            if (string.IsNullOrWhiteSpace(raw)) return;
            var loaded = System.Text.Json.JsonSerializer.Deserialize(raw, OnaJsonContext.Default.SnoozedTargetArray);
            if (loaded is null) return;
            var now = UtcNow();
            foreach (var s in loaded)
            {
                // Drop already-expired entries so they don't linger.
                if (s.ExpiresAt > now && !string.IsNullOrEmpty(s.TargetKey))
                    _snoozed[s.TargetKey] = s;
            }
            if (_snoozed.Count > 0)
            {
                SnoozeVersion++;
                OnAlarmsChanged?.Invoke();
            }
        }
        // Narrow catches surface OOM / thread-aborts to the global
        // boundary instead of swallowing them; corrupt storage and
        // missing JS interop both fall back to "start empty" without
        // taking down the alarm pipeline.
        catch (System.Text.Json.JsonException ex)
        {
            Console.WriteLine($"[alarm.snooze] hydrate skipped: malformed json: {ex.Message}");
        }
        catch (Microsoft.JSInterop.JSException ex)
        {
            Console.WriteLine($"[alarm.snooze] hydrate skipped: localStorage unavailable: {ex.Message}");
        }
        catch (Microsoft.JSInterop.JSDisconnectedException) { /* page tear-down race */ }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"[alarm.snooze] hydrate skipped: {ex.Message}");
        }
    }

    private async Task PersistSnoozesAsync()
    {
        try
        {
            var arr = _snoozed.Values.ToArray();
            var json = System.Text.Json.JsonSerializer.Serialize(arr, OnaJsonContext.Default.SnoozedTargetArray);
            await _kv.SetAsync(SnoozeStorageKey, json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            Console.WriteLine($"[alarm.snooze] persist skipped: serialize: {ex.Message}");
        }
        catch (Microsoft.JSInterop.JSException ex)
        {
            Console.WriteLine($"[alarm.snooze] persist skipped: localStorage: {ex.Message}");
        }
        catch (Microsoft.JSInterop.JSDisconnectedException) { /* page tear-down */ }
    }

    public void Evaluate(NavigationData data, IReadOnlyCollection<AisVessel> vessels)
        => Evaluate(data, () => vessels);

    public void Evaluate(NavigationData data, Func<IReadOnlyCollection<AisVessel>> vesselsProvider)
    {
        var now = UtcNow();
        // A negative gap means the wall clock stepped back (NTP or GPS
        // correcting a bad RTC). Treating it as "too soon" would skip
        // every evaluation until the clock caught up, possibly an hour.
        var sinceLast = now - _lastEvaluation;
        if (sinceLast >= TimeSpan.Zero && sinceLast.TotalMilliseconds < EvaluationIntervalMs) return;
        _lastEvaluation = now;
        var vessels = vesselsProvider();

        SweepExpiredSnoozes(now);
        SweepExpiredDismissCooldowns(now);

        var ctx = new AlarmEvaluationContext(data, vessels, _settings, now, IsSnoozed);
        var disabledRules = _settings.DisabledAlarmRules;

        // Every rule gets a chance to produce an alarm. Rather than a
        // first-wins model, we collect all hits and stack them so a depth
        // warning doesn't hide a closing ferry (and vice versa). The
        // display order is severity-then-priority; the rules themselves
        // stay ignorant of the stack.
        _thisTick.Clear();
        foreach (var rule in _rules)
        {
            // Per-rule kill-switch from Settings -> Alarms. Skipping
            // CheckMany entirely also means a rule that maintains
            // internal state (latch, anchor, ...) will see that state
            // freeze while disabled, which is what the helm wants:
            // re-enabling should pick up the current world without
            // having to remember a paused-mid-anchor sample. The
            // already-active drop loop below removes any alarms the
            // rule had raised before the helm flipped its toggle.
            if (rule.Id.IsDisabledIn(disabledRules)) continue;
            // CheckMany wraps Check by default (single rule -> one alarm),
            // so existing rules don't need to change. The
            // ServerNotificationsAlarmRule overrides it to surface every
            // active server notification on each tick.
            foreach (var alarm in rule.CheckMany(ctx))
            {
                // Per-alarm check as well: the server-notification
                // bridge emits alarms carrying a local rule's id (e.g.
                // a course-provider arrival is APPROACH), and the
                // helm's APPROACH toggle must silence both sources.
                if (alarm.RuleId.IsDisabledIn(disabledRules)) continue;
                _thisTick[new AlarmKey(alarm.RuleId, alarm.TargetKey)] = (alarm, rule);
            }
        }
        KeepOneCpaPerTargetWithOtherServer();

        bool changed = false;

        // Remove alarms that didn't fire this tick and whose rule wants
        // auto-clear. Latching rules (WIND SHIFT) stay in the stack until
        // the user dismisses them.
        // Evaluate runs multi-Hz under bursty SK feeds, so the drop list
        // is allocated only when something actually needs dropping
        // rather than on every tick (as a Where + Select + ToList would).
        // Disabled-rule sweep: if the helm just flipped a rule to
        // disabled, any alarms it had raised stay in _active because
        // the rule is no longer being evaluated (so the auto-clear
        // path can't see "missing this tick"). Drop them here too,
        // regardless of AutoClear, so a SHALLOW (or even latching
        // WIND SHIFT) banner disappears the moment the helm
        // un-arms its rule.
        List<AlarmKey>? toDrop = null;
        foreach (var kv in _active)
        {
            bool ruleDisabled = kv.Value.Rule.Id.IsDisabledIn(disabledRules)
                || kv.Key.RuleId.IsDisabledIn(disabledRules);
            bool autoClearMissing = !_thisTick.ContainsKey(kv.Key) && kv.Value.Rule.AutoClear;
            if (ruleDisabled || autoClearMissing)
            {
                toDrop ??= new List<AlarmKey>(2);
                toDrop.Add(kv.Key);
            }
        }
        if (toDrop is not null)
        {
            foreach (var key in toDrop)
            {
                LogHistory(_active[key].Info, now, DismissReason.AutoCleared);
                _active.Remove(key);
                // The boat's CPA banner moved to another source: the
                // helm's mute stays with the boat.
                if (!CpaSiblingFiring(key)) _muted.Remove(MuteKey(key));
                changed = true;
            }
            InvalidateActiveCache();
        }

        // Add-or-update from this tick's hits.
        foreach (var (key, (raw, rule)) in _thisTick)
        {
            var info = ApplyMute(key, raw);
            if (_active.TryGetValue(key, out var existing))
            {
                // Same rule + same target. A severity change or a message
                // update should update the stored entry. Message-only
                // changes don't re-arm the audio, so a steady alarm
                // stays quiet tick to tick.
                if (existing.Info != info)
                {
                    _active[key] = new ActiveEntry(info, rule);
                    InvalidateActiveCache();
                    changed = true;
                }
            }
            else
            {
                // New (or re-emerging) alarm. Check the dismiss-cooldown:
                // the helmsman already told us they saw this exact
                // (rule, target); don't immediately re-fire, unless
                // severity has escalated since then.
                if (IsInDismissCooldown(key, info.Severity, now)) continue;
                _active[key] = new ActiveEntry(info, rule);
                InvalidateActiveCache();
                changed = true;
            }
        }

        ReleaseCpaMutesWithoutAlarm();
        if (changed) FireAlarmsChanged();
    }

    public Task DismissAsync()
    {
        if (_active.Count == 0) return Task.CompletedTask;
        var now = UtcNow();
        var pendingAcks = new List<IAlarmAcknowledger>();
        foreach (var (key, e) in _active)
        {
            LogHistory(e.Info, now, DismissReason.UserDismissed);
            RecordDismissCooldown(key, e.Info.Severity, now);
            // Notify the owning rule so rule-specific rearm policies (e.g.
            // SHALLOW's 5 min non-shallow gate) can capture the dismissal.
            e.Rule.OnDismissed(e.Info, now);
            // Cross-plotter ack: the source-specific Acknowledger handle
            // owns the dispatch (SignalK v2 -> POST /notifications/{id}/
            // acknowledge today; future transports add their own impl).
            // Collected here, fired below once local state is clear so
            // the server's delta echo can't race re-rendering.
            if (e.Info.Acknowledger is { CanAcknowledge: true } ack)
                pendingAcks.Add(ack);
        }
        _active.Clear();
        _muted.Clear();
        InvalidateActiveCache();
        FireAlarmsChanged();
        FireAcknowledge(pendingAcks);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public void Clear(AlarmInfo alarm)
    {
        var key = new AlarmKey(alarm.RuleId, alarm.TargetKey);
        if (!_active.Remove(key, out var removed)) return;
        _muted.Remove(MuteKey(key));
        InvalidateActiveCache();
        LogHistory(removed.Info, UtcNow(), DismissReason.AutoCleared);
        FireAlarmsChanged();
    }

    public Task DismissAsync(AlarmInfo alarm)
    {
        var key = new AlarmKey(alarm.RuleId, alarm.TargetKey);
        if (!_active.Remove(key, out var removed)) return Task.CompletedTask;
        _muted.Remove(MuteKey(key));
        InvalidateActiveCache();
        var now = UtcNow();
        LogHistory(removed.Info, now, DismissReason.UserDismissed);
        RecordDismissCooldown(key, removed.Info.Severity, now);
        removed.Rule.OnDismissed(removed.Info, now);
        FireAlarmsChanged();
        // Cross-plotter ack via the per-alarm acknowledger handle, which
        // keeps the manager transport-neutral.
        if (removed.Info.Acknowledger is { CanAcknowledge: true } ack)
            FireAcknowledge(new[] { ack });
        return Task.CompletedTask;
    }

    /// <summary>Fire-and-forget invoke of each acknowledger handle.
    /// Failures are silent at this layer: the local dismiss already
    /// happened, and a network blip on the ack shouldn't roll the UI
    /// back. The acknowledger implementation owns its own logging /
    /// retry policy (e.g. SignalKNotificationAcknowledger forwards to
    /// the per-call-timeout NotificationsApi). The next delta tick
    /// reconciles state if the ack didn't propagate.</summary>
    private static void FireAcknowledge(IReadOnlyList<IAlarmAcknowledger> acks)
    {
        if (acks.Count == 0) return;
        foreach (var ack in acks)
        {
            // Discard the task; transport-specific failure handling
            // belongs to the acknowledger.
            _ = ack.AcknowledgeAsync();
        }
    }

    public Task MuteAsync(AlarmInfo alarm)
    {
        var key = new AlarmKey(alarm.RuleId, alarm.TargetKey);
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
        if (!info.Muteable)
        {
            _muted.Remove(MuteKey(key));
            return info;
        }
        if (info.Severity > mutedAt)
        {
            _muted.Remove(MuteKey(key));
            return info;
        }
        return info.Audible ? info with { Audible = false } : info;
    }

    public Task SnoozeActiveAsync()
    {
        var top = ActiveAlarm;
        if (top is null) return Task.CompletedTask;
        return SnoozeAsync(top);
    }

    public Task SnoozeAsync(AlarmInfo alarm)
    {
        // Life-safety alarms (SART / MOB / EPIRB) refuse snooze even
        // if asked. Belt-and-braces with the UI hiding the button -
        // a programmatic caller or a rogue JS call shouldn't be able
        // to silence a beacon.
        if (!alarm.Snoozeable) return Task.CompletedTask;
        if (alarm.TargetKey is null) return Task.CompletedTask;
        var now = UtcNow();
        var label = alarm.TargetLabel ?? alarm.TargetKey;
        _snoozed[alarm.TargetKey] = new SnoozedTarget(
            alarm.TargetKey, label, now.AddMinutes(SnoozeDurationMinutes));
        SnoozeVersion++;

        // Remove every active alarm referring to this target, not just the
        // snoozed one - all CPA fields for "vessels.a" should go quiet
        // together. Manual scan to avoid the LINQ enumerator + List
        // alloc on a path the helm hits routinely (one snooze tap
        // per alarm). Preserves the original no-cleanup-when-empty
        // semantics: when no active alarms match, the rest of the
        // method (cooldown drop, FireAlarmsChanged, persistence)
        // still runs - the snooze itself is the meaningful change.
        List<AlarmKey>? toDrop = null;
        foreach (var kv in _active)
        {
            if (kv.Key.TargetKey == alarm.TargetKey)
            {
                toDrop ??= new List<AlarmKey>(2);
                toDrop.Add(kv.Key);
            }
        }
        if (toDrop is not null)
        {
            foreach (var key in toDrop)
            {
                LogHistory(_active[key].Info, now, DismissReason.UserSnoozed);
                _active.Remove(key);
                _muted.Remove(MuteKey(key));
            }
            InvalidateActiveCache();
        }

        // Snooze is stronger than dismiss-cooldown; drop any cooldowns
        // for this target so the UI state doesn't carry stale "I saw
        // this" records behind the longer snooze window. Same lazy-
        // alloc pattern as toDrop above.
        List<AlarmKey>? coolKeys = null;
        foreach (var k in _dismissCooldown.Keys)
        {
            if (k.TargetKey == alarm.TargetKey)
            {
                coolKeys ??= new List<AlarmKey>(2);
                coolKeys.Add(k);
            }
        }
        if (coolKeys is not null)
            foreach (var k in coolKeys) _dismissCooldown.Remove(k);

        FireAlarmsChanged();
        return PersistSnoozesAsync();
    }

    public Task UnsnoozeAsync(string targetKey)
    {
        if (!_snoozed.Remove(targetKey)) return Task.CompletedTask;
        SnoozeVersion++;
        FireAlarmsChanged();
        return PersistSnoozesAsync();
    }

    private void LogHistory(AlarmInfo info, DateTime at, DismissReason reason)
    {
        _history.Insert(0, new DismissedAlarm(info, at, reason));
        if (_history.Count > MaxDismissedHistory)
            _history.RemoveAt(_history.Count - 1);
    }

    private void FireAlarmsChanged()
    {
        OnAlarmsChanged?.Invoke();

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
        bool changed =
            (_lastSounding is null) != (sounding is null)
            || (_lastSounding is not null && sounding is not null && (
                _lastSounding.RuleId != sounding.RuleId
                || _lastSounding.TargetKey != sounding.TargetKey
                || _lastSounding.Severity != sounding.Severity));

        if (changed)
        {
            _lastSounding = sounding;
            OnAlarmChanged?.Invoke(sounding);
        }
    }

    private void SweepExpiredSnoozes(DateTime now)
    {
        if (_snoozed.Count == 0) return;
        // Manual loop + lazy-allocated list so the per-Tick sweep
        // doesn't allocate an enumerator chain + List<> when no
        // entries have expired (the typical case once an active
        // snooze is in place: the user sets it for an hour, the
        // sweep runs every tick of that hour and finds nothing).
        List<string>? expired = null;
        foreach (var kv in _snoozed)
        {
            if (now < kv.Value.ExpiresAt) continue;
            (expired ??= new List<string>(2)).Add(kv.Key);
        }
        if (expired is null) return;
        foreach (var k in expired) _snoozed.Remove(k);
        SnoozeVersion++;
        // Fire-and-forget: persist the shrunk list so a reload won't
        // see already-expired entries. Safe to race with other
        // PersistSnoozes calls because the write is full-replace.
        _ = PersistSnoozesAsync();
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
        List<AlarmKey>? drop = null;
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
                (drop ??= new List<AlarmKey>(2)).Add(siblingWins ? key : siblingKey);
            }
        }
        if (drop is null) return;
        foreach (var key in drop) _thisTick.Remove(key);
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
        if (_muted.Count == 0) return;
        List<AlarmKey>? release = null;
        foreach (var muteKey in _muted.Keys)
        {
            if (muteKey.RuleId != AlarmRuleId.Cpa) continue;
            bool showing = false;
            foreach (var id in AlarmRuleId.Cpa.CooldownFamily())
            {
                if (_active.ContainsKey(new AlarmKey(id, muteKey.TargetKey))) { showing = true; break; }
            }
            if (!showing) (release ??= new List<AlarmKey>(1)).Add(muteKey);
        }
        if (release is null) return;
        foreach (var k in release) _muted.Remove(k);
    }

    /// <summary>True when another CPA source fires on the same boat this
    /// tick.</summary>
    private bool CpaSiblingFiring(AlarmKey key)
    {
        if (!key.RuleId.IsCpa()) return false;
        foreach (var id in AlarmRuleId.Cpa.CooldownFamily())
        {
            if (id != key.RuleId && _thisTick.ContainsKey(new AlarmKey(id, key.TargetKey))) return true;
        }
        return false;
    }

    /// <inheritdoc/>
    public bool IsSnoozed(string targetKey)
    {
        if (!_snoozed.TryGetValue(targetKey, out var s)) return false;
        if (UtcNow() < s.ExpiresAt) return true;
        _snoozed.Remove(targetKey);
        SnoozeVersion++;
        return false;
    }

    private void RecordDismissCooldown(AlarmKey key, AlarmSeverity severity, DateTime now)
    {
        // Per-rule window: CPA (local or a server plugin's) gets 15 min instead of the default 30s
        // (see CpaDismissCooldownSeconds for rationale). The key is
        // (rule, target), so dismissing one CPA target never silences
        // another. Other rules keep the default; add cases here as more
        // long-cycle threats surface a similar "dismissing every 30s is
        // noise" pattern.
        int seconds = key.RuleId.IsCpa()
            ? CpaDismissCooldownSeconds
            : DismissCooldownSeconds;
        var cooldown = new DismissCooldown(now.AddSeconds(seconds), severity);
        _dismissCooldown[key] = cooldown;
        // The local CPA rule and the server plugins judge the same boat;
        // a dismiss of one must keep the others down too, or the boat
        // comes straight back from another source.
        foreach (var sibling in key.RuleId.CooldownFamily())
        {
            if (sibling != key.RuleId)
                _dismissCooldown[new AlarmKey(sibling, key.TargetKey)] = cooldown;
        }
    }

    /// <summary>True if the alarm should be suppressed this tick. Cooldown
    /// silences re-fires of the same (rule, target) at the same or lower
    /// severity; an escalation (Warning -> Danger) bypasses because the
    /// helmsman's earlier acknowledgment doesn't cover the worsened case.</summary>
    private bool IsInDismissCooldown(AlarmKey key, AlarmSeverity newSeverity, DateTime now)
    {
        if (!_dismissCooldown.TryGetValue(key, out var c)) return false;
        if (now >= c.Until)
        {
            _dismissCooldown.Remove(key);
            return false;
        }
        // Escalation breaks the cooldown. Equal severity is still suppressed
        // - the helmsman already acknowledged this exposure.
        return newSeverity <= c.DismissedAtSeverity;
    }

    private void SweepExpiredDismissCooldowns(DateTime now)
    {
        if (_dismissCooldown.Count == 0) return;
        // Same shape as SweepExpiredSnoozes - manual walk +
        // lazy-allocated list. Cooldowns sit in the dict for
        // CpaDismissCooldownSeconds (15 min on CPA) or 30 s
        // on others, so most sweeps during the cooldown find
        // nothing expired.
        List<AlarmKey>? expired = null;
        foreach (var kv in _dismissCooldown)
        {
            if (now < kv.Value.Until) continue;
            (expired ??= new List<AlarmKey>(2)).Add(kv.Key);
        }
        if (expired is null) return;
        foreach (var k in expired) _dismissCooldown.Remove(k);
    }

    private readonly record struct AlarmKey(AlarmRuleId RuleId, string? TargetKey);
    private readonly record struct ActiveEntry(AlarmInfo Info, IAlarmRule Rule);
    private readonly record struct DismissCooldown(DateTime Until, AlarmSeverity DismissedAtSeverity);
}
