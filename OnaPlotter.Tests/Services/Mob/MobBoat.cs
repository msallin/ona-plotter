using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>
/// One plotter page against a small SignalK server: MOB alarms, waypoints,
/// the notification stream and browser storage. Nothing here waits or
/// changes thread, so a test drives every ordering itself: requests can be
/// held and answered one by one, stream deltas are delivered on demand, and
/// the clock moves only when told to.
/// </summary>
internal sealed class MobBoat : IDisposable
{
    public enum Outcome
    {
        /// <summary>Applied and answered.</summary>
        Ok,
        /// <summary>Never reached the server.</summary>
        Fail,
        /// <summary>Applied, but the answer was lost.</summary>
        AnswerLost,
    }

    /// <summary><c>Land</c> lets the server act on the request;
    /// <c>Complete</c> answers it, acting first if it has not.</summary>
    public sealed record Request(string Verb, string Id, DateTimeOffset SentAt, Action Land, Action<Outcome> Complete);

    /// <param name="Tail">The alarm is at notifications.mob.&lt;Tail&gt;, or
    /// at the path without a name (<see cref="Bare"/>).</param>
    /// <param name="RaisedAt">Null for a plugin's: the server only dates
    /// those raised through its API, and adds its own fix to them.</param>
    /// <param name="Source">The delta's <c>$source</c>.</param>
    /// <param name="Context">The vessel it was raised for.</param>
    /// <param name="Data">Where the plotter that raised it says it
    /// is.</param>
    /// <param name="Location">Where aboard it was raised.</param>
    private sealed record Alarm(string Id, string Tail, string Source, string? Context, string Message, DateTimeOffset? RaisedAt,
        NotificationPositionDto? Data, DateTimeOffset? ClearedAt, string? Location = null)
    {
        public string State => ClearedAt is null ? "emergency" : "normal";
        public bool IsPlugins => RaisedAt is null;
        public NotificationPositionDto? Position => RaisedAt is null ? null : new(BoatLat, BoatLon);
    }

    /// <summary>The boat's own fix on the server.</summary>
    public const double BoatLat = 54.6, BoatLon = 10.3;

    private readonly Dictionary<string, Alarm> _alarms = [];
    /// <summary>What each source last said at each path of this boat, the
    /// latest last. Unlike the list it keeps a cleared alarm.</summary>
    private readonly List<Alarm> _stated = [];
    private readonly Dictionary<string, string> _raisedAt = [];
    private readonly HashSet<string> _raisedAfterClear = [];
    private readonly HashSet<string> _unread = [];
    private readonly Dictionary<string, SignalkWaypoint> _pins = [];
    private readonly Queue<Action> _stream = new();
    private int _nextServerId;
    private readonly int _thread = Environment.CurrentManagedThreadId;

    public MobBoat()
    {
        Clock.SetUtcNow(new DateTimeOffset(2026, 5, 3, 12, 0, 0, TimeSpan.Zero));
        OpenPage();
    }

    public FakeTimeProvider Clock { get; } = new();
    public Storage Disk { get; } = new();

    // The page. Replaced as a whole by a reload.
    public MobService Service { get; private set; } = null!;
    public ServerNotificationStore Store { get; private set; } = null!;
    public FakeWaypointCache Chart { get; private set; } = null!;
    public FakeToastService Toasts { get; } = new();
    public ResolvedPositionStore Positions { get; private set; } = null!;
    private FakeSignalkClient _signalk = null!;
    /// <summary>The page learns which vessel is this boat only with the
    /// first delta.</summary>
    public bool LateHello
    {
        get;
        init
        {
            field = value;
            if (value) _signalk.SelfContext = null;
        }
    }
    /// <summary>How the server's list names this boat.</summary>
    public string? ListedContext { get; init; } = FakeSignalkClient.OwnContext;
    /// <summary>The page's own background work: startup and reconnects.</summary>
    public Task Startup { get; private set; } = Task.CompletedTask;

    /// <summary>Requests that have not been answered.</summary>
    public List<Request> InFlight { get; } = [];
    /// <summary>What the raises said of their MOB.</summary>
    public List<NotificationPayload> Raised { get; } = [];
    /// <summary>What the server's list holds that is no MOB of this
    /// boat's.</summary>
    public Dictionary<string, ServerNotificationEnvelope> OtherListed { get; } = [];
    /// <summary>Every request sent, as "VERB id".</summary>
    public List<string> Sent { get; } = [];
    /// <summary>Park requests in <see cref="InFlight"/> rather than
    /// answering at once.</summary>
    public bool HoldRequests { get; set; }
    /// <summary>Verbs that fail although the link is up.</summary>
    public HashSet<string> FailingVerbs { get; } = [];
    /// <summary>How they fail: the status the server answers with, null for
    /// no answer.</summary>
    public int? FailureStatus { get; set; }
    /// <summary>What such a failure says, null for no reason.</summary>
    public string? FailureText { get; set; } = "network";
    /// <summary>Requests throw instead of failing.</summary>
    public bool RequestsThrow { get; set; }
    /// <summary>Verbs whose requests throw.</summary>
    public HashSet<string> ThrowingVerbs { get; } = [];
    /// <summary>The server takes raises but answers 501 to a clear, as with
    /// <c>manageNotifications</c> off.</summary>
    public bool ClearsNothing { get; init; }
    /// <summary>A part of the page fails at every change of an
    /// alarm.</summary>
    public bool SubscriberThrows { get; init; }
    /// <summary>The MOBs, by their message, that fail to be applied the next
    /// time: a fault of our own.</summary>
    public HashSet<string> FailingOnce { get; } = [];
    public RecordingLogger<MobService> Log { get; } = new();
    /// <summary>A part of the page fails at every change of a pin.</summary>
    public bool ChartThrows { get; init; }
    /// <summary>The server refuses a raise at a path of the caller's
    /// choice, and names the path after the alarm.</summary>
    public bool MobEndpointOnly { get; init; }
    /// <summary>The stream is up.</summary>
    public bool LinkUp { get; private set; }
    /// <summary>Requests reach the server.</summary>
    public bool HttpUp { get; private set; }
    /// <summary>A request left on another thread than the test's: .NET
    /// runs the extra continuations of a task several callers await on the
    /// thread pool, and the outcome then depends on timing.</summary>
    public bool RanOffThread { get; private set; }

    public int SentCount(string verb) => Sent.Count(s => s.StartsWith(verb + " ", StringComparison.Ordinal));

    // ---- What the helm sees ----------------------------------------

    public IEnumerable<string> ShownMobs => Store.Active
        .Where(n => n.Path.StartsWith("notifications.mob", StringComparison.Ordinal))
        .Select(n => n.Message ?? "");

    public ServerNotification? ShownAt(string id) =>
        Store.TryGet(MobPath.Of(id), out var entry) ? entry : null;

    // ---- What the boat's server holds -------------------------------

    /// <summary>The MOBs armed on the server, by the tail of their path. A
    /// raise the server took twice is one MOB with two alarms.</summary>
    public IEnumerable<(string Tail, string Message)> ServerMobs =>
        _alarms.Values.Where(IsUp).Select(a => (a.Tail, a.Message)).Distinct();

    public int ServerAlarmCount => _alarms.Values.Count(IsUp);

    private bool IsUp(Alarm alarm) => alarm.ClearedAt is null && alarm.Context == ListedContext;

    public IEnumerable<SignalkWaypoint> ServerPins => _pins.Values;

    /// <summary>The MOB last raised at a path, whatever became of
    /// it.</summary>
    public string? RaisedAt(string? tail) => tail is null ? null : _raisedAt.GetValueOrDefault(tail);

    /// <summary>Whether a repeated raise reached the server after the MOB
    /// was cleared there.</summary>
    public bool WasRaisedAfterClear(string message) => _raisedAfterClear.Contains(message);

    /// <summary>Whether the page once asked for the last word on a MOB
    /// raised here and got no answer.</summary>
    public bool WasLeftInTheDark(string message) => _unread.Any(tail => RaisedAt(tail) == message);

    /// <summary>Another plotter raises a MOB, at a path of its own unless
    /// told where. Returns the tail of its path.</summary>
    public string RaiseElsewhere(string message, string? tail = null, string? location = null)
    {
        var id = NextId();
        return ServerRaise(message, id, tail ?? (MobEndpointOnly ? id : NextId()), Api, Clock.GetUtcNow(), location: location);
    }

    /// <summary>Stands for the tail of the path
    /// <c>notifications.mob</c>.</summary>
    public const string Bare = "notifications.mob";

    /// <summary>The tail of the path the plugin raises its MOBs on.</summary>
    public string PluginTail { get; init; } = "beacon";
    private const string Api = "notificationsApi";
    private readonly Dictionary<string, string> _pluginAlarmIds = [];

    /// <summary>A plugin raises a MOB: always at the same path, with the
    /// same alarm id until the server restarts, without a date, and nobody
    /// but the plugin can clear it. Its last one need not have ended.
    /// Others, by <paramref name="source"/>, share the path.</summary>
    public string RaiseFromPlugin(string message, string source = "plugin") =>
        ServerRaise(message, PluginAlarmId(source), PluginTail, source, null);

    private string PluginAlarmId(string source) =>
        _pluginAlarmIds.TryGetValue(source, out var id) ? id : _pluginAlarmIds[source] = NextId();

    /// <summary>The MOB of another vessel, raised by its beacon: in the
    /// server's list only, and nobody here can clear it.</summary>
    public void RaiseOnOtherVessel(string message)
    {
        var id = NextId();
        _alarms[id] = new(id, PluginTail, "ais", "vessels.urn:mrn:imo:mmsi:972111222", message, null, null, null);
    }

    /// <summary>Another plotter clears a MOB and deactivates its pin, or the
    /// plugins there end theirs, or only <paramref name="source"/>.</summary>
    public void ClearElsewhere(string tail, string? source = null)
    {
        foreach (var alarm in _alarms.Values.Where(a => a.Tail == tail && IsUp(a) && (source is null || a.Source == source)).ToArray()) End(alarm);
        foreach (var pin in _pins.Values)
            if (pin.MobAlarmId == tail) pin.IsMobActive = false;
    }

    /// <summary>The server forgets every alarm; waypoints are on its
    /// disk.</summary>
    public void RestartServer()
    {
        Drop();
        _alarms.Clear();
        _stated.Clear();
        _pluginAlarmIds.Clear();
    }

    private string NextId() => $"00000000-0000-4000-8000-{++_nextServerId:D12}";

    private string ServerRaise(string message, string id, string tail, string source, DateTimeOffset? raisedAt,
        NotificationPositionDto? data = null, string? location = null)
    {
        _raisedAt[tail] = message;
        if (LastAt(tail) is { } last && last.ClearedAt is not null && last.Message == message) _raisedAfterClear.Add(message);
        State(new Alarm(id, tail, source, ListedContext, message, raisedAt, data, null, location));
        return tail;
    }

    private Alarm? LastAt(string tail) => _stated.FindLast(a => a.Tail == tail);

    private ApiResult ServerClear(string id)
    {
        if (ClearsNothing) return ApiResult.Fail("Core notification management is disabled on this server.", 501);
        ForgetOldAlarms();
        // The server's answer to an id it does not hold.
        if (!_alarms.TryGetValue(id, out var alarm)) return ApiResult.Fail("Alarm not found!", 400);
        if (alarm.IsPlugins) return ApiResult.Fail("Alarm cannot be cleared!", 400);
        End(alarm);
        return ApiResult.Ok;
    }

    private void End(Alarm alarm) => State(alarm with { ClearedAt = alarm.ClearedAt ?? Clock.GetUtcNow() });

    private void State(Alarm alarm)
    {
        _alarms[alarm.Id] = alarm;
        _stated.RemoveAll(a => a.Tail == alarm.Tail && a.Source == alarm.Source);
        _stated.Add(alarm);
        Publish(alarm);
    }

    /// <summary>A cleared alarm stays listed as normal for two minutes.</summary>
    private void ForgetOldAlarms()
    {
        foreach (var (id, alarm) in _alarms.ToArray())
            if (alarm.ClearedAt is { } at && Clock.GetUtcNow() - at > TimeSpan.FromMinutes(2)) _alarms.Remove(id);
    }

    private void Publish(Alarm alarm)
    {
        if (!LinkUp) return;
        var store = Store;
        _stream.Enqueue(() => store.Apply(MobPath.Of(alarm.Tail), alarm.State, alarm.Message, alarm.Id,
            new NotificationStatus(false, false, false, true),
            (alarm.Data ?? alarm.Position)?.Latitude, (alarm.Data ?? alarm.Position)?.Longitude,
            alarm.RaisedAt?.UtcDateTime, methodIncludesSound: true, source: alarm.Source, location: alarm.Location));
    }

    /// <summary>The server sends the last word of every source once more, as
    /// it does to a new subscriber.</summary>
    public void RepeatStream()
    {
        foreach (var alarm in _stated) Publish(alarm);
    }

    public int StreamBacklog => _stream.Count;

    public void LoseStream() => _stream.Clear();

    public void DeliverNext()
    {
        if (!_stream.TryDequeue(out var delta)) return;
        _signalk.SelfContext = FakeSignalkClient.OwnContext;
        delta();
    }

    public void DeliverStream()
    {
        while (_stream.Count > 0) DeliverNext();
    }

    // ---- Link and page ----------------------------------------------

    public void Connect()
    {
        HttpUp = true;
        if (LinkUp) return;
        LinkUp = true;
        JoinServer();
    }

    private void JoinServer()
    {
        Chart.Load(ServerPins.Select(Copy));
        RepeatStream();
        _signalk.Connect();
    }

    /// <summary>Drops the link like the SignalK client does: the store is
    /// reset, then the edge is announced. Repeats while already down, as
    /// every failed reconnect does.</summary>
    public void Drop(Func<Request, Outcome>? inFlight = null)
    {
        // Down first: what the page then sends does not get through.
        LinkUp = false;
        DropHttp(inFlight);
        DropStream();
    }

    /// <summary>Requests stop getting through; the stream stays.</summary>
    public void DropHttp(Func<Request, Outcome>? inFlight = null)
    {
        HttpUp = false;
        foreach (var request in InFlight.ToArray()) request.Complete(inFlight?.Invoke(request) ?? Outcome.Fail);
    }

    public void RestoreHttp() => HttpUp = true;

    /// <summary>Drops the stream alone; requests still get through.</summary>
    public void DropStream()
    {
        LinkUp = false;
        _stream.Clear();
        Store.Reset();
        _signalk.Disconnect();
    }

    /// <summary>Closes the page and opens it again. Requests on the wire
    /// are abandoned; those <paramref name="applied"/> picks still reach
    /// the server.</summary>
    public void Reload(Func<Request, bool>? applied = null)
    {
        // Copied first: the page takes them with it.
        var onTheWire = InFlight.ToArray();
        Service.Dispose();
        foreach (var request in onTheWire)
            if (applied?.Invoke(request) == true) request.Land();
        InFlight.Clear();
        _stream.Clear();
        OpenPage();
    }

    private void OpenPage()
    {
        Store = new ServerNotificationStore(Clock);
        Store.OnPathChanged += _ => { if (SubscriberThrows) throw new InvalidOperationException("subscriber"); };
        Chart = new FakeWaypointCache { Changed = () => { if (ChartThrows) throw new InvalidOperationException("chart"); } };
        _signalk = new FakeSignalkClient { SelfContext = LateHello ? null : FakeSignalkClient.OwnContext };
        Positions = new ResolvedPositionStore(Disk);
        Service = new MobService(new Notifications(this), Store, Disk, Positions, Clock,
            Log, new Waypoints(this), Chart, Toasts, _signalk);
        var refuse = Store.RefuseMob!;
        Store.RefuseMob = (path, alarm) => FailingOnce.Remove(alarm.Message ?? "")
            ? throw new InvalidOperationException("a fault of our own")
            : refuse(path, alarm);
        Startup = Service.InitializeAsync();
        if (LinkUp) JoinServer();
    }

    /// <summary>Lets everything finish on a working link.</summary>
    public void Settle()
    {
        HoldRequests = false;
        FailingVerbs.Clear();
        RequestsThrow = false;
        Disk.Failing = false;
        Disk.ReleaseAll();
        foreach (var request in InFlight.ToArray()) request.Complete(Outcome.Ok);
        Connect();
        _signalk.SelfContext = FakeSignalkClient.OwnContext;
        for (int i = 0; i < 5; i++)
        {
            DeliverStream();
            Clock.Advance(TimeSpan.FromMinutes(1));
        }
        DeliverStream();
    }

    public void Dispose() => Service.Dispose();

    // ---- Requests ---------------------------------------------------

    private Task<T> Send<T>(string verb, string id, Func<T> apply, Func<int?, T> fail, CancellationToken ct)
    {
        RanOffThread |= Environment.CurrentManagedThreadId != _thread;
        Sent.Add($"{verb} {id}");
        if (RequestsThrow || ThrowingVerbs.Contains(verb))
        {
            if (verb == "STATE") _unread.Add(id);
            throw new InvalidOperationException("request");
        }
        var failed = fail(null);
        if (!HttpUp || FailingVerbs.Contains(verb))
        {
            if (verb == "STATE") _unread.Add(id);
            return Task.FromResult(HttpUp ? fail(FailureStatus) : failed);
        }
        if (!HoldRequests) return Task.FromResult(apply());

        // Continuations run inside Complete, so the caller's next steps
        // have happened when it returns.
        var answer = new TaskCompletionSource<T>();
        Request? request = null;
        var result = failed;
        bool landed = false;
        void Land()
        {
            if (landed) return;
            landed = true;
            result = apply();
        }
        request = new Request(verb, id, Clock.GetUtcNow(), Land, outcome =>
        {
            if (!InFlight.Remove(request!)) return;
            if (outcome != Outcome.Fail) Land();
            if (outcome != Outcome.Ok && verb == "STATE") _unread.Add(id);
            answer.TrySetResult(outcome == Outcome.Ok ? result : failed);
        });
        InFlight.Add(request);
        ct.Register(() =>
        {
            if (InFlight.Remove(request)) answer.TrySetCanceled(ct);
        });
        return answer.Task;
    }

    private sealed class Notifications(MobBoat boat) : INotificationsApi
    {
        private ApiResult<string> FailedValue(int? status) => ApiResult<string>.Fail(boat.FailureText, status);
        private ApiResult Failed(int? status) => ApiResult.Fail(boat.FailureText, status);

        public Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default) =>
            boat.Send("POST", message ?? "", () =>
                {
                    var id = boat.NextId();
                    return ApiResult<string>.Ok(boat.ServerRaise(message ?? "", id, id, Api, boat.Clock.GetUtcNow()));
                },
                FailedValue, ct);

        public Task<ApiResult> ClearAsync(string notificationId, CancellationToken ct = default) =>
            boat.Send("DELETE", notificationId, () => boat.ServerClear(notificationId), Failed, ct);

        public Task<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>> ListActiveAsync(CancellationToken ct = default) =>
            boat.Send("LIST", "",
                () => ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Ok(boat.List()), status => ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Fail("network", status), ct);

        public Task<ApiResult<string>> ReadStateAsync(string path, CancellationToken ct = default) =>
            boat.Send("STATE", path["mob.".Length..], () => boat.LastAt(path["mob.".Length..]) is { } last
                    ? ApiResult<string>.Ok(last.State)
                    : ApiResult<string>.Fail("not found", 404),
                FailedValue, ct);

        public Task<ApiResult> AcknowledgeAsync(string notificationId, CancellationToken ct = default) =>
            Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> SilenceAsync(string notificationId, CancellationToken ct = default) =>
            Task.FromResult(ApiResult.Ok);
        public Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default) =>
            boat.MobEndpointOnly
                ? Task.FromResult(ApiResult<string>.Fail("Cannot POST", 404))
                : boat.Send("POST", body.Message, () =>
                {
                    boat.Raised.Add(body);
                    var id = boat.NextId();
                    boat.ServerRaise(body.Message, id, path["mob.".Length..], Api, boat.Clock.GetUtcNow(), body.Position);
                    return ApiResult<string>.Ok(id);
                }, FailedValue, ct);
    }

    private Dictionary<string, ServerNotificationEnvelope> List()
    {
        ForgetOldAlarms();
        return _alarms.ToDictionary(a => a.Key, a => new ServerNotificationEnvelope(
            a.Value.Context, MobPath.Of(a.Value.Tail),
            new ServerNotificationDto(a.Key, a.Value.State, a.Value.Message,
                new NotificationStatusDto(false, false, false, true),
                a.Value.Position, a.Value.RaisedAt?.UtcDateTime,
                a.Value.Data is { } at ? JsonSerializer.SerializeToElement(
                    new { position = new { latitude = at.Latitude, longitude = at.Longitude } }) : null,
                a.Value.Location)))
            .Concat(OtherListed).ToDictionary();
    }

    private sealed class Waypoints(MobBoat boat) : IWaypointApi
    {
        private ApiResult Failed(int? status) => ApiResult.Fail(boat.FailureText, status);

        public Task<ApiResult> PutWithIdAsync(string id, string name, double lat, double lon,
            string? description, bool? isMob, bool? isActive, string? mobAlarmId,
            DateTime? createdAt, CancellationToken ct = default) =>
            boat.Send(isActive == true ? "PIN" : "UNPIN", id, () => boat.Put(new SignalkWaypoint
            {
                Id = id, Name = name, Latitude = lat, Longitude = lon, CreatedAt = createdAt,
                IsMob = isMob == true, IsMobActive = isActive == true, MobAlarmId = mobAlarmId,
            }), Failed, ct);

        public Task<ApiResult> UpdateMobAsync(SignalkWaypoint waypoint, string name, string? description,
            bool isActive, string? mobAlarmId, CancellationToken ct = default) =>
            boat.Send(isActive ? "REPIN" : "UNPIN", waypoint.Id, () => boat.Put(new SignalkWaypoint
            {
                Id = waypoint.Id, Name = name, Latitude = waypoint.Latitude, Longitude = waypoint.Longitude,
                CreatedAt = waypoint.CreatedAt, IsMob = true, IsMobActive = isActive,
                MobAlarmId = mobAlarmId,
            }), Failed, ct);

        public Task<ApiResult<SignalkWaypoint>> GetAsync(string id, CancellationToken ct = default) =>
            boat.Send("GETPIN", id, () => boat._pins.TryGetValue(id, out var pin)
                    ? ApiResult<SignalkWaypoint>.Ok(Copy(pin))
                    : ApiResult<SignalkWaypoint>.Fail("not found", 404),
                status => ApiResult<SignalkWaypoint>.Fail("network", status), ct);

        public Task<ResourceList<SignalkWaypoint>> GetAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResourceWriteResult<SignalkWaypoint>> CreateAsync(NewWaypoint waypoint,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResourceWriteResult<SignalkWaypoint>> UpdateAsync(SignalkWaypoint waypoint, string? name,
            string? description, WaypointMove? move = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private ApiResult Put(SignalkWaypoint waypoint)
    {
        _pins[waypoint.Id] = waypoint;
        return ApiResult.Ok;
    }

    private static SignalkWaypoint Copy(SignalkWaypoint w) => new()
    {
        Id = w.Id, Name = w.Name, Latitude = w.Latitude, Longitude = w.Longitude, CreatedAt = w.CreatedAt,
        IsMob = w.IsMob, IsMobActive = w.IsMobActive, MobAlarmId = w.MobAlarmId,
    };

    /// <summary>Browser storage, shared by every page of the test.</summary>
    internal sealed class Storage : IKeyValueStore
    {
        private readonly Dictionary<string, string> _items = [];
        private readonly HashSet<string> _outdated = [];
        private readonly List<TaskCompletionSource> _parked = [];
        private readonly List<Action> _heldReads = [];

        /// <summary>Writes throw, as a full or blocked localStorage does.</summary>
        public bool Failing { get; set; }
        /// <summary>Reads wait for <see cref="AnswerReads"/>, and then have
        /// what was stored when they were asked for.</summary>
        public bool HoldReads { get; set; }
        /// <summary>Reads throw.</summary>
        public bool Unreadable { get; set; }
        /// <summary>Writes store their value but complete only on release.</summary>
        public bool Slow { get; set; }
        /// <summary>Writes neither store their value nor complete.</summary>
        public bool Hanging { get; set; }
        /// <summary>False while a key holds an older value than the page
        /// last tried to write.</summary>
        public bool UpToDate => _outdated.Count == 0;

        public void ReleaseAll()
        {
            Slow = false;
            foreach (var write in _parked.ToArray()) write.TrySetResult();
            _parked.Clear();
        }

        public void AnswerReads()
        {
            HoldReads = false;
            foreach (var answer in _heldReads.ToArray()) answer();
            _heldReads.Clear();
        }

        public Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            if (Unreadable) throw new InvalidOperationException("storage blocked");
            var value = _items.GetValueOrDefault(key);
            if (!HoldReads) return Task.FromResult(value);
            var read = new TaskCompletionSource<string?>();
            _heldReads.Add(() => read.SetResult(value));
            return read.Task;
        }

        public Task SetAsync(string key, string value, CancellationToken ct = default) =>
            Write(key, () => _items[key] = value);

        public Task RemoveAsync(string key, CancellationToken ct = default) =>
            Write(key, () => _items.Remove(key));

        private Task Write(string key, Action apply)
        {
            if (Failing)
            {
                _outdated.Add(key);
                throw new InvalidOperationException("storage full");
            }
            if (Hanging)
            {
                _outdated.Add(key);
                return new TaskCompletionSource().Task;
            }
            apply();
            _outdated.Remove(key);
            if (!Slow) return Task.CompletedTask;
            var parked = new TaskCompletionSource();
            _parked.Add(parked);
            return parked.Task;
        }
    }
}
