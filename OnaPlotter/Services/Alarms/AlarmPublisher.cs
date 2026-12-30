using System.Text.Json;
using System.Text.Json.Serialization;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Publishes the alarms this plotter raises itself (CPA, SHALLOW, WIND
/// SHIFT, anchor, DEADMAN, HAZARD) through the Signal K v2 notifications
/// API, so every other plotter on the server shows them
/// (<see cref="ServerNotificationsAlarmRule"/>) and loses them when they end.
/// <list type="bullet">
/// <item>Which alarm goes where is the rule's to say
/// (<see cref="IAlarmRule.GetPublishPath"/>). All that stand are published
/// (<see cref="IAlarmManager.AllActiveEntries"/>), not only those the banner
/// has room for, but none that came from the server: it would loop.</item>
/// <item>Each path has one loop (<see cref="WorkAsync"/>) that sends one
/// request at a time until the server states what the alarm is now. So a
/// late clear cannot wipe a newer raise, and the last change wins.</item>
/// <item>The server makes up a new id for every raise and states
/// <c>normal</c> at the path when any id there is cleared. Raising an
/// alarm again (it got worse, the link came back) therefore clears the old
/// id first and waits for the answer; the other way round the other
/// plotters would lose the alarm.</item>
/// <item>Another plotter that ends its alarm at the path takes ours off the
/// others too, and an alarm of ours is raised again when the path stays
/// empty (<see cref="PublishedPath.CheckAt"/>).</item>
/// <item>A mute here silences the notification, once per raise. Another
/// plotter that silences it mutes the alarm here.</item>
/// <item>Nothing is sent without a link. The server may have restarted, so
/// every alarm that stands is raised again when the link is back.</item>
/// <item>The server keeps an alarm until somebody clears it. What fails is
/// therefore tried again (<see cref="PublishedPath.RetryAt"/>), what it
/// refuses over the next link (<see cref="PublishedPath.Refused"/>), and the
/// ids on the server are kept in the browser's storage: a page that was
/// closed or reloaded clears them when it opens again. The tabs of a browser
/// share that record: each leaves alone what another says is its own
/// (<see cref="ITabHolds"/>).</item>
/// <item>A raise without an answer may have landed, under an id nobody told.
/// Each one therefore carries a tag, and the server's list is searched for it
/// before the path goes on (<see cref="FindRaiseAsync"/>).</item>
/// </list>
/// Nobody waits for the requests; the alarm sounds here whatever becomes of
/// them. Failures go to the server's log (<see cref="ClientErrorRelay"/>).
/// </summary>
public sealed class AlarmPublisher : IAsyncDisposable
{
    /// <summary>How long <see cref="DisposeAsync"/> waits for the clears, so
    /// a stuck server does not hold up leaving the page.</summary>
    public static readonly TimeSpan DisposeBudget = TimeSpan.FromSeconds(2);

    /// <summary>What the tabs of this browser have on the server.</summary>
    internal const string StorageKey = "alarms.published.v1";

    /// <summary>The topic of <see cref="ITabHolds"/>: the
    /// <see cref="PublishedAlarm.Key"/> of each alarm on the server.</summary>
    private const string TabTopic = "ona.publishedAlarms";

    /// <summary>How long the alarms wait for the storage and the other tabs to
    /// say what the last session left. It must not hold them back for
    /// good.</summary>
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(2);

    /// <summary>How long a path may be empty while an alarm of ours stands
    /// there. Our own clear and raise empty it too, until their echoes have
    /// come.</summary>
    private static readonly TimeSpan EmptyPathWait = TimeSpan.FromSeconds(5);

    private readonly IAlarmManager _manager;
    private readonly INotificationsApi _api;
    private readonly PublishedAlarmTracker _tracker;
    private readonly ServerNotificationStore _store;
    private readonly ISignalkClient _signalk;
    private readonly ClientErrorRelay _relay;
    private readonly TimeProvider _time;
    private readonly IKeyValueStore _storage;
    private readonly ITabHolds _tabs;
    private readonly ITimer _timer;
    private readonly long _startedAt;

    /// <summary>The paths with an alarm, or with something left of
    /// one.</summary>
    private readonly Dictionary<string, PublishedPath> _paths = new(StringComparer.Ordinal);

    /// <summary>What the record may hold of this tab's; the rest there is of
    /// other tabs.</summary>
    private readonly HashSet<PublishedAlarm> _recorded = [];
    private bool _isSaving;
    private bool _isSaveDue;

    /// <summary>Counts the links lost, so an answer can be told from one to a
    /// request of an earlier link.</summary>
    private int _link;
    private int _round;
    private bool _isStorageRead;
    private bool _disposed;

    public AlarmPublisher(IAlarmManager manager, INotificationsApi api,
        PublishedAlarmTracker tracker, ServerNotificationStore store, ISignalkClient signalk,
        ClientErrorRelay relay, IKeyValueStore storage, ITabHolds tabs, TimeProvider time)
    {
        _manager = manager;
        _api = api;
        _tracker = tracker;
        _store = store;
        _signalk = signalk;
        _relay = relay;
        _time = time;
        _startedAt = time.GetTimestamp();
        _storage = storage;
        _tabs = tabs;
        _timer = time.CreateTimer(static s => ((AlarmPublisher)s!).TimerDue(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _manager.OnAlarmsChanged += Reconcile;
        _store.OnPathChanged += HandleServerPathChanged;
        _signalk.OnConnectionChanged += HandleConnectionChanged;
        _ = TakeOverAsync();
    }

    private TimeSpan Now => _time.GetElapsedTime(_startedAt);

    /// <summary>Takes over what the last session left on the server. No alarm
    /// is raised before: the clear of an old id has to come first.</summary>
    private async Task TakeOverAsync()
    {
        try
        {
            using var budget = new CancellationTokenSource(ReadBudget, _time);
            foreach (var alarm in await ReadLeftAsync(budget.Token))
            {
                var p = PathAt(alarm.Path);
                if (alarm.Id is { } id) p.ToClear.Add(id);
                else if (p.UnansweredTag is null) p.UnansweredTag = alarm.Tag;
                // A path looks for one lost raise; the next session takes another.
                else continue;
                _recorded.Add(alarm);
            }
            if (_recorded.Count > 0) Save();
        }
        catch (Exception ex) { _ = LogWarnAsync($"alarm.publish could not read {StorageKey}: {ex.Message}"); }
        _isStorageRead = true;
        Reconcile();
    }

    /// <summary>What the record holds of tabs that are gone. One the browser
    /// has suspended does not answer and counts as gone: its alarm is cleared,
    /// and raised again when that tab wakes and finds the path
    /// empty.</summary>
    private async Task<PublishedAlarm[]> ReadLeftAsync(CancellationToken budget)
    {
        var left = Read(await _storage.GetAsync(StorageKey, budget).WaitAsync(budget));
        if (left.Length == 0) return left;
        try
        {
            var elsewhere = await _tabs.HeldElsewhereAsync(TabTopic).WaitAsync(budget);
            // Read again: a tab whose raise was answered meanwhile holds its id
            // now, not the tag read before.
            var still = Read(await _storage.GetAsync(StorageKey, budget).WaitAsync(budget));
            return [.. left.Where(a => still.Contains(a) && !elsewhere.Contains(a.Key))];
        }
        catch (OperationCanceledException) { return left; }
    }

    private PublishedAlarm[] OnServer => [.. _paths.Values.SelectMany(p => p.OnServer)];

    /// <summary>Tells the other tabs and the record what this tab has on the
    /// server. Nobody waits for it.</summary>
    private void Save()
    {
        _ = _tabs.SetHeldAsync(TabTopic, [.. OnServer.Select(a => a.Key)]);
        _isSaveDue = true;
        if (!_isSaving) _ = SaveAsync();
    }

    /// <summary>Puts this tab's alarms into the record in the place of those it
    /// had there. One write is out at a time, and the last one has the newest
    /// state.</summary>
    private async Task SaveAsync()
    {
        _isSaving = true;
        while (_isSaveDue)
        {
            _isSaveDue = false;
            try
            {
                var json = await _storage.GetAsync(StorageKey);
                var own = OnServer;
                _recorded.UnionWith(own);
                PublishedAlarm[] all = [.. Read(json).Where(a => !_recorded.Contains(a)), .. own];
                bool isSaved = await _storage.ReplaceIfEqualsAsync(StorageKey, json, all.Length == 0 ? null
                    : JsonSerializer.Serialize(all, OnaJsonContext.Default.PublishedAlarmArray));
                if (isSaved) _recorded.IntersectWith(own);
                // Another tab wrote in between.
                else _isSaveDue = true;
            }
            catch (Exception ex) { _ = LogWarnAsync($"alarm.publish could not save {StorageKey}: {ex.Message}"); }
        }
        _isSaving = false;
    }

    /// <summary>The usable entries of the record. An unreadable one holds none,
    /// and is written over.</summary>
    private PublishedAlarm[] Read(string? json)
    {
        if (json is null) return [];
        try
        {
            var alarms = JsonSerializer.Deserialize(json, OnaJsonContext.Default.PublishedAlarmArray) ?? [];
            return Array.FindAll(alarms, a => a is { Path.Length: > 0, Key.Length: > 0 });
        }
        catch (JsonException) { return []; }
    }

    private PublishedPath PathAt(string path)
    {
        if (!_paths.TryGetValue(path, out var p)) _paths[path] = p = new PublishedPath(path);
        return p;
    }

    /// <summary>Tells each path what its alarm is now and starts what there
    /// is to do.</summary>
    private void Reconcile()
    {
        if (_disposed || !_isStorageRead) return;
        _round++;
        foreach (var (alarm, rule) in _manager.AllActiveEntries)
        {
            // Only an alarm from the server has one.
            if (alarm.Acknowledger is not null) continue;
            if (rule.GetPublishPath(alarm) is not { Length: > 0 } path) continue;
            var p = PathAt(path);
            // The highest ranked comes first.
            if (p.Round == _round) continue;
            p.Round = _round;
            p.State(alarm);
        }
        foreach (var p in _paths.Values)
        {
            if (p.Round != _round) p.State(null);
        }
        foreach (var p in _paths.Values) Work(p);
    }

    /// <summary>Another plotter ended or silenced an alarm at a path of this
    /// one. The bridge rule skips our own paths, so without the mute here the
    /// plotter that raised the alarm would be the one still sounding. Only the
    /// id that is there now counts, and only for the severity it was raised at:
    /// a silence from before an escalation must not mute the worse
    /// condition.</summary>
    private void HandleServerPathChanged(string path)
    {
        if (!_paths.TryGetValue(path, out var p) || p.Id is null) return;
        if (!_store.TryGet(path, out var stated))
        {
            p.CheckAt = Now + EmptyPathWait;
            ArmTimer();
            return;
        }
        if (stated.Id != p.Id || stated.Status is not { Silenced: true }) return;
        if (p.Alarm is not { Audible: true } alarm || alarm.Severity != p.Severity) return;
        // The server holds the silence already.
        p.IsSilenceSent = true;
        _ = _manager.MuteAsync(alarm);
    }

    private void HandleConnectionChanged()
    {
        if (_signalk.IsConnected)
        {
            Reconcile();
            return;
        }
        _link++;
        foreach (var p in _paths.Values)
        {
            p.Retire();
            p.AskAgain();
            p.RetryAtOnce();
            _tracker.Release(p.Path);
        }
        ArmTimer();
    }

    private void TimerDue()
    {
        foreach (var p in _paths.Values)
        {
            if (p.CheckAt <= Now)
            {
                p.CheckAt = null;
                if (!_store.Contains(p.Path)) p.Retire();
            }
            Work(p);
        }
        ArmTimer();
    }

    /// <summary>Sets the timer for the retry or check that is due next, if
    /// there is one.</summary>
    private void ArmTimer()
    {
        if (_disposed) return;
        var next = PublishedPath.Never;
        if (_signalk.IsConnected)
        {
            foreach (var p in _paths.Values)
            {
                if (!p.IsBusy && p.RetryAt < next) next = p.RetryAt.Value;
                if (p.CheckAt < next) next = p.CheckAt.Value;
            }
        }
        var wait = next - Now;
        _timer.Change(next == PublishedPath.Never ? Timeout.InfiniteTimeSpan : wait > TimeSpan.Zero ? wait : TimeSpan.Zero,
            Timeout.InfiniteTimeSpan);
    }

    private void Work(PublishedPath p)
    {
        if (!p.IsBusy && !(p.RetryAt > Now)) p.Work = WorkAsync(p);
    }

    private async Task WorkAsync(PublishedPath p)
    {
        p.IsBusy = true;
        p.RetryAt = null;
        try
        {
            while (_signalk.IsConnected && await StepAsync(p)) { }
        }
        // Nobody waits for this task, and a path left busy would do nothing
        // more for the session.
        catch (Exception ex)
        {
            _ = LogWarnAsync($"alarm.publish failed at {p.Path}: {ex}");
            p.RetryLater(Now);
            if (p.Id is null) _tracker.Release(p.Path);
        }
        finally
        {
            p.IsBusy = false;
            ArmTimer();
        }
    }

    /// <summary>Sends the next request that brings the server to what the
    /// alarm is now. False when there is none, or when it failed.</summary>
    private async Task<bool> StepAsync(PublishedPath p)
    {
        var alarm = p.Alarm;
        if (alarm is not null && p.Id is { } id && p.Severity == alarm.Severity)
        {
            if (alarm.Audible || p.IsSilenceSent) return false;
            await SilenceAsync(p, id);
            return true;
        }
        p.Retire();
        if (p.UnansweredTag is { } tag)
        {
            // Its echo is ours, if it landed.
            if (!p.HasFailed) _tracker.Add(p.Path);
            return await FindRaiseAsync(p, tag);
        }
        if (p.ToClear.Count == 0 && alarm is null)
        {
            if (p.Refused.Count > 0)
            {
                // What stands on the server shows here too, as on every plotter.
                _tracker.Release(p.Path);
                return false;
            }
            _paths.Remove(p.Path);
            _tracker.Remove(p.Path);
            return false;
        }
        // Before the raise, so that its echo is known for ours without the id.
        if (alarm is not null || !p.HasFailed) _tracker.Add(p.Path);
        return p.ToClear.Count > 0
            ? await ClearAsync(p, p.ToClear[0])
            : await RaiseAsync(p, alarm!);
    }

    private async Task<bool> RaiseAsync(PublishedPath p, AlarmInfo alarm)
    {
        bool isDanger = alarm.Severity == AlarmSeverity.Danger;
        // Saved before the request: the page may close while it is out.
        p.UnansweredTag = Guid.NewGuid().ToString();
        p.Severity = alarm.Severity;
        Save();
        var payload = new NotificationPayload(
            State: isDanger ? "alarm" : "warn",
            // The server ignores it on a raise and states its own, with sound:
            // a warning sounds on the other plotters too.
            Method: isDanger ? ["visual", "sound"] : ["visual"],
            Message: alarm.Message,
            Tag: p.UnansweredTag);
        int link = _link;
        ApiResult<string> r;
        try { r = await _api.RaiseAsync(p.Path, payload); }
        // It may have landed all the same.
        catch (Exception ex) { r = ApiResult<string>.Fail(ex.ToString()); }

        if (r is { Success: true, Value: { } id })
        {
            p.RaisedAs(id);
            // Raised for the link before: maybe on a server that restarted since.
            if (link != _link) p.Retire();
            p.RetryAtOnce();
            Save();
            _ = LogInfoAsync($"alarm.publish ok rule={alarm.RuleId} path={p.Path} id={id}");
            return true;
        }
        _ = LogWarnAsync($"alarm.publish raise failed for {p.Path}: {r.StatusCode} {r.Error}");
        bool mayHaveLanded = ApiResult.IsNoAnswer(r.StatusCode);
        if (!mayHaveLanded)
        {
            p.UnansweredTag = null;
            Save();
        }
        if (link != _link || p.Alarm?.Severity != alarm.Severity) return true;
        // Its echo must not show here as another plotter's alarm.
        if (mayHaveLanded) _tracker.Release(p.Path);
        else _tracker.Remove(p.Path);
        // The server will say the same again to the same alarm.
        if (r.StatusCode is 400 or 401 or 403 or 404 or 501) p.RetryAt = PublishedPath.Never;
        else p.RetryLater(Now);
        return false;
    }

    /// <summary>Asks the server whether the raise that got no answer landed.
    /// If so its id takes the place of the answer: the notification stands, or
    /// is cleared when the alarm is another by now, over, or of the last
    /// session.</summary>
    private async Task<bool> FindRaiseAsync(PublishedPath p, string tag)
    {
        int link = _link;
        ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>> list;
        try { list = await _api.ListActiveAsync(); }
        catch (Exception ex) { list = ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Fail(ex.ToString()); }

        // The server of the link before says nothing about this one.
        if (link != _link) return true;
        if (list.Value is not { } active)
        {
            _ = LogWarnAsync($"alarm.publish could not look for the raise at {p.Path}: {list.Error}");
            p.RetryLater(Now);
            // As long as this fails, another plotter's alarm there must not be hidden.
            _tracker.Release(p.Path);
            return false;
        }
        // One that somebody cleared stays listed as normal for a while.
        string? id = active.FirstOrDefault(n => n.Value.Value is { } listed && listed.Tag == tag
            && ServerNotificationStore.MapSeverity(listed.State) is not null).Key;
        p.UnansweredTag = null;
        if (id is not null)
        {
            p.RaisedAs(id);
            p.RetryAtOnce();
            _tracker.Add(p.Path);
            // What other plotters did there meanwhile was not known to be about ours.
            HandleServerPathChanged(p.Path);
            _ = LogInfoAsync($"alarm.publish found path={p.Path} id={id}");
        }
        Save();
        return true;
    }

    /// <summary>Clears one id. It is done with once the server has cleared it,
    /// or knows no such alarm or request. Without an answer it holds the raise
    /// back, as the clear may still land; a refusal does not.</summary>
    private async Task<bool> ClearAsync(PublishedPath p, string id)
    {
        int link = _link;
        ApiResult r;
        try { r = await _api.ClearAsync(id); }
        catch (Exception ex) { r = ApiResult.Fail(ex.ToString()); }

        if (!r.Success) _ = LogWarnAsync($"alarm.publish clear failed for id={id}: {r.StatusCode} {r.Error}");
        bool isDone = r.Success || r.StatusCode is 400 or 404 or 501;
        // Another login may have come with the link.
        if (!isDone && link != _link) return true;
        p.ToClear.Remove(id);
        if (r.IsOutcomeUnknown || (!isDone && r.StatusCode >= 500 && p.Alarm is null))
        {
            // Last, so that one that keeps failing does not hold up the others.
            p.ToClear.Add(id);
            p.RetryLater(Now);
            // Nothing shows here for the path any more, so another plotter's
            // alarm there must not be hidden for as long as the clear fails.
            if (p.Alarm is null) _tracker.Release(p.Path);
            return false;
        }
        if (!isDone) p.Refused.Add(id);
        p.RetryAtOnce();
        Save();
        return true;
    }

    /// <summary>Silences the notification of a muted alarm. Tried once per
    /// raise: a server that refuses it would be asked again on every change,
    /// which for a CPA alarm is every tick. The alarm is muted here either
    /// way.</summary>
    private async Task SilenceAsync(PublishedPath p, string id)
    {
        p.IsSilenceSent = true;
        ApiResult r;
        try { r = await _api.SilenceAsync(id); }
        catch (Exception ex) { r = ApiResult.Fail(ex.ToString()); }
        if (!r.Success) _ = LogWarnAsync($"alarm.publish silence failed for id={id}: {r.StatusCode} {r.Error}");
    }

    /// <summary>Clears what this plotter has on the server. What is not done
    /// within <see cref="DisposeBudget"/> is left to the next
    /// session.</summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _manager.OnAlarmsChanged -= Reconcile;
        _store.OnPathChanged -= HandleServerPathChanged;
        _signalk.OnConnectionChanged -= HandleConnectionChanged;
        _timer.Dispose();

        var paths = _paths.Values.ToArray();
        foreach (var p in paths)
        {
            p.State(null);
            p.RetryAtOnce();
            Work(p);
        }
        using var budget = new CancellationTokenSource(DisposeBudget, _time);
        try { await Task.WhenAll(paths.Select(p => p.Work)).WaitAsync(budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    // The relay takes the log to the server, where it can be read over SSH.
    private Task LogInfoAsync(string message) => _relay.ReportAsync($"[INFO] {message}");

    private Task LogWarnAsync(string message) => _relay.ReportAsync($"[WARN] {message}");

    /// <summary>What this plotter wants stated at a path, and what it has
    /// there.</summary>
    private sealed class PublishedPath(string path)
    {
        /// <summary><see cref="RetryAt"/> when a retry is of no use.</summary>
        public static readonly TimeSpan Never = TimeSpan.MaxValue;

        private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(60);
        private int _failures;

        public string Path { get; } = path;

        /// <summary>The alarm as it is now; null once it has ended.</summary>
        public AlarmInfo? Alarm { get; private set; }

        /// <summary>The <see cref="Reconcile"/> that found the alarm
        /// last.</summary>
        public int Round { get; set; }

        /// <summary>The notification that states the alarm, null when there
        /// is none.</summary>
        public string? Id { get; set; }

        /// <summary>The tag of a raise that has no answer yet, or got
        /// none.</summary>
        public string? UnansweredTag { get; set; }

        /// <summary>At which severity <see cref="Id"/>, or the raise of
        /// <see cref="UnansweredTag"/>, was raised. Null for one of the last
        /// session: it states no alarm of this one.</summary>
        public AlarmSeverity? Severity { get; set; }
        public bool IsSilenceSent { get; set; }

        /// <summary>Notifications of ours that are over.</summary>
        public List<string> ToClear { get; } = [];

        /// <summary>Those the server would not clear, for want of a login or
        /// for a fault of its own. They wait for <see cref="AskAgain"/>.</summary>
        public List<string> Refused { get; } = [];

        /// <summary>What is on the server, or may be.</summary>
        public IEnumerable<PublishedAlarm> OnServer
        {
            get
            {
                foreach (var id in ToClear) yield return new(Path, id);
                foreach (var id in Refused) yield return new(Path, id);
                if (Id is not null) yield return new(Path, Id);
                if (UnansweredTag is not null) yield return new(Path, null, UnansweredTag);
            }
        }

        /// <summary>After a failure: when the path goes on, by
        /// <see cref="AlarmPublisher.Now"/>. An alarm that starts, ends or
        /// changes its severity does not wait for it, nor does a new
        /// link.</summary>
        public TimeSpan? RetryAt { get; set; }

        /// <summary>The last request got no answer, or was refused for
        /// now.</summary>
        public bool HasFailed => _failures > 0;

        public bool IsBusy { get; set; }
        public Task Work { get; set; } = Task.CompletedTask;

        /// <summary>When to see whether another alarm has come to the path that
        /// was cleared while <see cref="Id"/> stood there.</summary>
        public TimeSpan? CheckAt { get; set; }

        public void State(AlarmInfo? alarm)
        {
            if (alarm?.Severity != Alarm?.Severity)
            {
                RetryAtOnce();
                // No raise waits for them any more.
                if (alarm is null) AskAgain();
            }
            Alarm = alarm;
        }

        /// <summary>The refused ones are to be cleared again.</summary>
        public void AskAgain()
        {
            ToClear.AddRange(Refused);
            Refused.Clear();
        }

        public void RetryLater(TimeSpan now) =>
            RetryAt = now + TimeSpan.FromMilliseconds(Backoff.Delay(FirstRetry.TotalMilliseconds, ++_failures, MaxRetry.TotalMilliseconds));

        public void RetryAtOnce()
        {
            RetryAt = null;
            _failures = 0;
        }

        /// <summary>The server has the raise, as <paramref name="id"/>.</summary>
        public void RaisedAs(string id)
        {
            Id = id;
            UnansweredTag = null;
            IsSilenceSent = false;
        }

        /// <summary><see cref="Id"/> no longer states the alarm.</summary>
        public void Retire()
        {
            CheckAt = null;
            if (Id is null) return;
            ToClear.Add(Id);
            Id = null;
        }
    }
}

/// <summary>A notification this plotter raised and has not cleared, as kept
/// for the next session: by its id, or by the tag of its raise while that has
/// no answer.</summary>
internal sealed record PublishedAlarm(string Path, string? Id, string? Tag = null)
{
    /// <summary>What the tabs know it by. No other alarm has the same.</summary>
    [JsonIgnore]
    public string Key => Id ?? Tag ?? "";
}
