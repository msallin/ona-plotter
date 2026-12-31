using System.Text.Json;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins when the Map page's chart list is fetched: on start, on a
/// connect edge while only the built-ins are listed, and on the retry
/// schedule while saved Signal K charts are missing (the charts plugin
/// answers an empty list until its MBTiles scan is done). The use case
/// throughout: the iPad boots before the Pi.
/// </summary>
public class ChartCatalogTests
{
    /// <summary>ChartApi stand-in: answers from a script (built-ins
    /// once the script runs out) and counts the calls.</summary>
    private sealed class ScriptedChartApi : IChartApi
    {
        private readonly Lock _gate = new();
        private readonly Queue<Task<ChartAnswer>> _answers = new();
        private readonly List<(int Target, TaskCompletionSource Signal)> _waiters = [];
        private int _calls;

        public int Calls { get { lock (_gate) return _calls; } }
        public List<CancellationToken> Tokens { get; } = [];

        public void Answer(ChartAnswer charts)
        {
            lock (_gate) _answers.Enqueue(Task.FromResult(charts));
        }

        /// <summary>Scripts a fetch that throws (a bug: ChartApi only
        /// throws on cancellation).</summary>
        public void Throw(Exception ex)
        {
            lock (_gate) _answers.Enqueue(Task.FromException<ChartAnswer>(ex));
        }

        /// <summary>Scripts an answer the test completes later.</summary>
        public TaskCompletionSource<ChartAnswer> Hold()
        {
            var answer = new TaskCompletionSource<ChartAnswer>();
            lock (_gate) _answers.Enqueue(answer.Task);
            return answer;
        }

        public IReadOnlyList<SignalkChart> BuiltIns { get; private set; } = BuiltInCharts.All;
        public event Action? BuiltInsChanged;
        public bool HasBuiltInsListeners => BuiltInsChanged is not null;

        public void ChangeBuiltIns(IReadOnlyList<SignalkChart> builtIns)
        {
            BuiltIns = builtIns;
            BuiltInsChanged?.Invoke();
        }

        /// <summary>The chart as <see cref="WithServer"/> lists it, or of another
        /// name; null for one of an unusable kind.</summary>
        public SignalkChart? Read(string id, JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) return null;
            var chart = WithServer(id)[^1];
            if (value.TryGetProperty("name", out var name)) chart.Name = name.GetString()!;
            return chart;
        }

        public Task<ChartAnswer> GetAllAsync(CancellationToken ct = default)
        {
            Task<ChartAnswer> answer;
            List<TaskCompletionSource> ready = [];
            lock (_gate)
            {
                _calls++;
                Tokens.Add(ct);
                answer = _answers.Count > 0 ? _answers.Dequeue() : Task.FromResult<ChartAnswer>([.. BuiltIns]);
                for (int i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Target > _calls) continue;
                    ready.Add(_waiters[i].Signal);
                    _waiters.RemoveAt(i);
                }
            }
            foreach (var signal in ready) signal.TrySetResult();
            return answer;
        }

        /// <summary>Completes once <paramref name="count"/> fetches were
        /// made; throws after 10 s so a broken loop fails by name.</summary>
        public Task WaitForCallsAsync(int count)
        {
            TaskCompletionSource signal;
            lock (_gate)
            {
                if (_calls >= count) return Task.CompletedTask;
                signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, signal));
            }
            return signal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>The saved choices the retry gate reads.</summary>
    private sealed class SavedCharts(string[] enabled, string[] quickBar) : IChartSettings
    {
        public bool ChartsSeeded => true;
        public IReadOnlySet<string> EnabledChartIds { get; } = new HashSet<string>(enabled);
        public IReadOnlySet<string> EnabledRouteIds { get; } = new HashSet<string>();
        public IReadOnlySet<string> QuickBarChartIds { get; } = new HashSet<string>(quickBar);
        public IReadOnlyList<string> ChartOrder => [];
        public Task MarkChartsSeededAsync() => Task.CompletedTask;
        public Task SetEnabledChartsAsync(IEnumerable<string> ids) => Task.CompletedTask;
        public Task SetEnabledRoutesAsync(IEnumerable<string> ids) => Task.CompletedTask;
        public Task SetQuickBarChartsAsync(IEnumerable<string> ids) => Task.CompletedTask;
        public Task SetChartOrderAsync(IEnumerable<string> ids) => Task.CompletedTask;
    }

    private sealed record Rig(
        ChartCatalog Catalog, ScriptedChartApi Api, FakeSignalkClient Client,
        TimerAwareFakeTimeProvider Time, List<IReadOnlyList<SignalkChart>> Changes,
        RecordingLogger<ChartCatalog> Log)
    {
        public IEnumerable<LogLevel> Levels => Log.Entries.Select(e => e.Level);
    }

    private static Rig New(bool connected, string[]? enabled = null, string[]? quickBar = null)
    {
        var api = new ScriptedChartApi();
        var client = new FakeSignalkClient();
        if (connected) client.Connect();
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);
        var log = new RecordingLogger<ChartCatalog>();
        var catalog = new ChartCatalog(
            api, client, new SavedCharts(enabled ?? ["osm", "sk-bahamas"], quickBar ?? []),
            time, log);
        var changes = new List<IReadOnlyList<SignalkChart>>();
        catalog.Changed += () => changes.Add(catalog.Charts);
        return new Rig(catalog, api, client, time, changes, log);
    }

    private static ChartAnswer BuiltIns() => [.. BuiltInCharts.All];

    private static ChartAnswer WithServer(params string[] ids) =>
        [.. BuiltInCharts.All, .. ids.Select(id => new SignalkChart
        {
            Identifier = id,
            Name = id,
            TilemapUrl = $"https://tile.example/{id}/{{z}}/{{x}}/{{y}}.png",
        })];

    private static string[] Ids(IReadOnlyList<SignalkChart> charts) =>
        [.. charts.Select(c => c.Identifier)];

    // --- NeedsRefetch ---

    [Test]
    [Arguments(true, false, new[] { "sk-a" }, new string[0], true)]     // saved server chart missing
    [Arguments(true, false, new string[0], new[] { "sk-a" }, true)]     // quick-bar server chart missing
    [Arguments(false, false, new[] { "sk-a" }, new string[0], false)]   // offline: nothing can answer
    [Arguments(true, true, new[] { "sk-a" }, new string[0], false)]     // server's charts already listed
    [Arguments(true, false, new[] { "osm", "openseamap" }, new[] { "osm" }, false)] // built-ins only saved
    [Arguments(true, false, new string[0], new string[0], false)]       // nothing saved
    public async Task NeedsRefetch_Truth_Table(
        bool connected, bool listsServer, string[] saved, string[] quickBar, bool expected)
    {
        var current = listsServer ? WithServer("sk-a") : BuiltIns();

        bool needs = ChartCatalog.NeedsRefetch(
            connected, current, new HashSet<string>(saved), new HashSet<string>(quickBar));

        await Assert.That(needs).IsEqualTo(expected);
    }

    [Test]
    public async Task Retry_Schedule_Is_Five_Waits_Over_About_A_Minute()
    {
        await Assert.That(ChartCatalog.RetrySchedule.Select(d => d.TotalSeconds))
            .IsEquivalentTo([2.0, 5.0, 10.0, 20.0, 30.0], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // --- Start and connect edges ---

    [Test]
    public async Task Offline_Boot_Then_Connect_Fetches_The_Server_Charts()
    {
        var rig = New(connected: false);

        await rig.Catalog.StartAsync();
        await rig.Catalog.Session;
        await Assert.That(rig.Api.Calls).IsEqualTo(1);
        await Assert.That(Ids(rig.Catalog.Charts)).IsEquivalentTo(["osm", "openseamap"]);

        rig.Api.Answer(WithServer("sk-bahamas"));
        rig.Client.Connect();
        await rig.Catalog.Session;

        await Assert.That(rig.Api.Calls).IsEqualTo(2);
        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-bahamas");
        await Assert.That(rig.Changes.Count).IsEqualTo(2);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(0);
    }

    [Test]
    public async Task Built_Ins_Answers_Are_Retried_On_The_Schedule_Then_Given_Up()
    {
        // Connected, but the charts plugin is still scanning: every
        // answer is built-ins only. One fetch, then a retry after each
        // scheduled wait, five in all, then nothing.
        var rig = New(connected: true);
        await rig.Catalog.StartAsync();

        for (int retry = 0; retry < ChartCatalog.RetrySchedule.Count; retry++)
        {
            var wait = ChartCatalog.RetrySchedule[retry];
            await rig.Time.WaitForTimersCreatedAsync(retry + 1);
            rig.Time.Advance(wait - TimeSpan.FromMilliseconds(1));
            await Assert.That(rig.Api.Calls).IsEqualTo(retry + 1);
            rig.Time.Advance(TimeSpan.FromMilliseconds(1));
            await rig.Api.WaitForCallsAsync(retry + 2);
        }
        await rig.Catalog.Session;

        await Assert.That(rig.Api.Calls).IsEqualTo(1 + ChartCatalog.RetrySchedule.Count);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(ChartCatalog.RetrySchedule.Count);
        await Assert.That(rig.Changes.Count).IsEqualTo(1);   // the first list only
    }

    [Test]
    public async Task Retries_Stop_At_The_First_Server_List()
    {
        var rig = New(connected: true);
        rig.Api.Answer(BuiltIns());
        rig.Api.Answer(BuiltIns());
        rig.Api.Answer(WithServer("sk-bahamas"));
        await rig.Catalog.StartAsync();

        await rig.Time.AdvanceWhenArmedAsync(1, ChartCatalog.RetrySchedule[0]);
        await rig.Time.AdvanceWhenArmedAsync(2, ChartCatalog.RetrySchedule[1]);
        await rig.Api.WaitForCallsAsync(3);
        await rig.Catalog.Session;

        await Assert.That(rig.Api.Calls).IsEqualTo(3);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(2);
        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-bahamas");
    }

    [Test]
    public async Task A_Quick_Bar_Server_Chart_Alone_Keeps_Retrying()
    {
        var rig = New(connected: true, enabled: ["osm"], quickBar: ["sk-bahamas"]);
        rig.Api.Answer(BuiltIns());
        rig.Api.Answer(WithServer("sk-bahamas"));
        await rig.Catalog.StartAsync();

        await rig.Time.AdvanceWhenArmedAsync(1, ChartCatalog.RetrySchedule[0]);
        await rig.Api.WaitForCallsAsync(2);
        await rig.Catalog.Session;

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-bahamas");
    }

    [Test]
    public async Task No_Retries_When_Only_Built_Ins_Are_Saved()
    {
        // A boat without Signal K charts: one fetch, never a poll.
        var rig = New(connected: true, enabled: ["osm", "openseamap"], quickBar: ["osm"]);

        await rig.Catalog.StartAsync();
        await rig.Catalog.Session;

        await Assert.That(rig.Api.Calls).IsEqualTo(1);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(0);
    }

    [Test]
    public async Task A_Late_Built_Ins_Answer_Never_Replaces_The_Server_List()
    {
        // The boot fetch hangs on a server that is still coming up; the
        // connect edge's fetch lists the server's charts; then the boot
        // fetch fails late (built-ins only). The server's charts stay.
        var rig = New(connected: false);
        var bootAnswer = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();
        rig.Api.Answer(WithServer("sk-bahamas"));
        rig.Client.Connect();
        await rig.Catalog.Session;
        await start;

        bootAnswer.SetResult(BuiltIns());

        await Assert.That(rig.Api.Calls).IsEqualTo(2);
        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-bahamas");
        await Assert.That(rig.Changes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Connect_Edge_With_Server_Charts_Listed_Finds_Those_Of_A_Plugin_That_Was_Late()
    {
        var rig = New(connected: true);
        rig.Api.Answer(WithServer("sk-bahamas"));
        rig.Api.Answer(WithServer("sk-bahamas", "sk-late"));
        await rig.Catalog.StartAsync();
        await rig.Catalog.Session;

        rig.Client.Disconnect();
        rig.Client.Connect();
        await rig.Catalog.Session;

        await Assert.That(rig.Api.Calls).IsEqualTo(2);
        await Assert.That(rig.Catalog.Charts.Any(c => c.Identifier == "sk-late")).IsTrue();
    }

    [Test]
    public async Task Disconnect_Edge_Fetches_Nothing_And_Stops_The_Retries()
    {
        var rig = New(connected: true);
        await rig.Catalog.StartAsync();
        await rig.Time.WaitForTimersCreatedAsync(1);

        rig.Client.Disconnect();
        await rig.Catalog.Session;
        rig.Time.Advance(TimeSpan.FromMinutes(5));

        await Assert.That(rig.Api.Calls).IsEqualTo(1);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(1);
    }

    [Test]
    public async Task Connect_Edge_Restarts_The_Schedule()
    {
        // Two retries in, the link drops and comes back: the edge fetches
        // at once and the next wait is the first one again.
        var rig = New(connected: true);
        await rig.Catalog.StartAsync();
        await rig.Time.AdvanceWhenArmedAsync(1, ChartCatalog.RetrySchedule[0]);
        await rig.Time.AdvanceWhenArmedAsync(2, ChartCatalog.RetrySchedule[1]);
        await rig.Api.WaitForCallsAsync(3);
        await rig.Time.WaitForTimersCreatedAsync(3);

        rig.Client.Disconnect();
        rig.Client.Connect();
        await rig.Api.WaitForCallsAsync(4);
        await rig.Time.WaitForTimersCreatedAsync(4);
        rig.Time.Advance(ChartCatalog.RetrySchedule[0]);
        await rig.Api.WaitForCallsAsync(5);

        await Assert.That(rig.Api.Calls).IsEqualTo(5);
        rig.Catalog.Dispose();
        await rig.Catalog.Session;
    }

    [Test]
    public async Task Connect_Edge_During_The_Boot_Fetch_Keeps_One_Schedule()
    {
        // The boot fetch is still out when the WebSocket connects, and
        // both answer built-ins only. The replaced boot session must not
        // start a wait of its own: one timer, and it is the new one's.
        var rig = New(connected: false);
        var bootAnswer = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();
        var bootSession = rig.Catalog.Session;
        rig.Client.Connect();                  // second fetch answers built-ins at once
        var edgeSession = rig.Catalog.Session;
        await rig.Time.WaitForTimersCreatedAsync(1);

        bootAnswer.SetResult(BuiltIns());
        await bootSession;
        await start;

        await Assert.That(rig.Api.Calls).IsEqualTo(2);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(1);
        await Assert.That(bootSession.IsCompleted).IsTrue();
        await Assert.That(edgeSession.IsCompleted).IsFalse();   // the timer is its wait
        await Assert.That(rig.Levels).DoesNotContain(LogLevel.Error);

        rig.Time.Advance(ChartCatalog.RetrySchedule[0]);
        await rig.Api.WaitForCallsAsync(3);
        rig.Catalog.Dispose();
        await edgeSession;
    }

    [Test]
    public async Task Disconnect_During_A_Fetch_Still_Applies_Its_Answer()
    {
        // The link drops while the fetch is out; the HTTP answer still
        // arrives with the server's charts. It is applied, and nothing
        // waits to retry.
        var rig = New(connected: true);
        var answer = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();

        rig.Client.Disconnect();
        answer.SetResult(WithServer("sk-bahamas"));
        await rig.Catalog.Session;
        await start;

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-bahamas");
        await Assert.That(rig.Changes.Count).IsEqualTo(1);
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(0);
    }

    [Test]
    public async Task A_Throwing_Chart_Api_Releases_The_Page_And_Logs_An_Error()
    {
        var rig = New(connected: true);
        rig.Api.Throw(new InvalidOperationException("bug"));

        await rig.Catalog.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await rig.Catalog.Session;

        await Assert.That(rig.Catalog.Charts).IsEmpty();
        await Assert.That(rig.Changes).IsEmpty();
        await Assert.That(rig.Levels).Contains(LogLevel.Error);
    }

    [Test]
    public async Task Exhausted_Retries_Warn_Once_Then_Log_Debug()
    {
        // A link that keeps dropping runs the schedule out on every
        // connect edge; only the first time is a warning.
        var rig = New(connected: true);
        await rig.Catalog.StartAsync();
        await RunOutTheScheduleAsync(rig, timersBefore: 0);

        rig.Client.Disconnect();
        rig.Client.Connect();
        await RunOutTheScheduleAsync(rig, timersBefore: ChartCatalog.RetrySchedule.Count);

        await Assert.That(rig.Levels).IsEquivalentTo(
            [LogLevel.Warning, LogLevel.Debug], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>Advances through every retry wait of the session in
    /// progress and waits for it to end.</summary>
    private static async Task RunOutTheScheduleAsync(Rig rig, int timersBefore)
    {
        for (int retry = 0; retry < ChartCatalog.RetrySchedule.Count; retry++)
            await rig.Time.AdvanceWhenArmedAsync(timersBefore + retry + 1, ChartCatalog.RetrySchedule[retry]);
        await rig.Catalog.Session;
    }

    [Test]
    [Arguments(new[] { "sk-a" }, new string[0], false)]           // every saved server chart listed
    [Arguments(new[] { "sk-a", "sk-b" }, new string[0], true)]    // a saved one missing
    [Arguments(new[] { "sk-a" }, new[] { "sk-b" }, true)]         // a quick-bar one missing
    [Arguments(new[] { "osm" }, new string[0], false)]            // only built-ins saved
    public async Task MissesSavedServerCharts_With_A_Partial_List(string[] saved, string[] quickBar, bool expected)
    {
        bool misses = ChartCatalog.MissesSavedServerCharts(
            WithServer("sk-a"), new HashSet<string>(saved), new HashSet<string>(quickBar));

        await Assert.That(misses).IsEqualTo(expected);
    }

    [Test]
    public async Task A_List_Missing_A_Saved_Chart_Keeps_Retrying()
    {
        // The plugin has scanned the first MBTiles file but not the
        // second: A is listed, B is saved and missing. Retry until B is.
        var rig = New(connected: true, enabled: ["sk-a", "sk-b"]);
        rig.Api.Answer(WithServer("sk-a"));
        rig.Api.Answer(WithServer("sk-a", "sk-b"));
        await rig.Catalog.StartAsync();

        await rig.Time.AdvanceWhenArmedAsync(1, ChartCatalog.RetrySchedule[0]);
        await rig.Api.WaitForCallsAsync(2);
        await rig.Catalog.Session;

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-b");
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(1);
    }

    [Test]
    public async Task Connect_Edge_With_A_Saved_Chart_Missing_Fetches()
    {
        // Offline for the boot fetch's retries: A listed, B missing. The
        // next connect edge fetches again.
        var rig = New(connected: false, enabled: ["sk-a", "sk-b"]);
        rig.Api.Answer(WithServer("sk-a"));
        await rig.Catalog.StartAsync();
        await rig.Catalog.Session;

        rig.Api.Answer(WithServer("sk-a", "sk-b"));
        rig.Client.Connect();
        await rig.Catalog.Session;

        await Assert.That(rig.Api.Calls).IsEqualTo(2);
        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-b");
    }

    [Test]
    public async Task An_Older_Server_Answer_Never_Replaces_A_Newer_One()
    {
        // The boot fetch (sent first) answers late with A under its former
        // name; the connect edge's fetch (sent second) already listed A and B.
        var rig = New(connected: false, enabled: ["sk-a", "sk-b"]);
        var bootAnswer = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();
        rig.Api.Answer(WithServer("sk-a", "sk-b"));
        rig.Client.Connect();
        await rig.Catalog.Session;
        await start;

        var former = WithServer("sk-a");
        former[^1].Name = "Former";
        bootAnswer.SetResult(former);

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-b");
        await Assert.That(rig.Catalog.Charts.Single(c => c.Identifier == "sk-a").Name).IsEqualTo("sk-a");
        await Assert.That(rig.Changes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task An_Older_Server_Answer_Still_Beats_A_Newer_Built_Ins_Answer()
    {
        // The newer fetch hit the plugin mid-restart (built-ins only);
        // the older one, answering late, carries the server's charts.
        var rig = New(connected: false, enabled: ["osm"]);
        var bootAnswer = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();
        rig.Client.Connect();                 // answers built-ins
        await rig.Catalog.Session;
        await start;

        bootAnswer.SetResult(WithServer("sk-a"));

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-a");
    }

    [Test]
    public async Task A_Fetch_Cancelled_By_Nobody_Here_Is_An_Error_And_Releases_The_Page()
    {
        // An HTTP timeout ends in a cancellation too.
        var rig = New(connected: true);
        rig.Api.Throw(new TaskCanceledException());

        await rig.Catalog.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await rig.Catalog.Session;

        await Assert.That(rig.Levels).IsEquivalentTo([LogLevel.Error]);
        rig.Catalog.Dispose();
    }

    // --- Dispose ---

    [Test]
    public async Task Dispose_During_A_Fetch_Applies_Nothing()
    {
        var rig = New(connected: true);
        var answer = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();

        rig.Catalog.Dispose();
        answer.SetResult(WithServer("sk-bahamas"));
        await rig.Catalog.Session;
        await start;   // a page awaiting the first list is released

        await Assert.That(rig.Catalog.Charts).IsEmpty();
        await Assert.That(rig.Changes).IsEmpty();
        await Assert.That(rig.Api.Tokens[0].IsCancellationRequested).IsTrue();
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(0);
    }

    [Test]
    public async Task Dispose_During_A_Retry_Wait_Stops_It()
    {
        var rig = New(connected: true);
        await rig.Catalog.StartAsync();
        await rig.Time.WaitForTimersCreatedAsync(1);

        rig.Catalog.Dispose();
        await rig.Catalog.Session;
        rig.Time.Advance(TimeSpan.FromMinutes(5));

        await Assert.That(rig.Api.Calls).IsEqualTo(1);
        // The wait saw the disposed source as cancelled, not as a fault.
        await Assert.That(rig.Catalog.Session.IsCanceled || rig.Catalog.Session.IsFaulted).IsFalse();
        await Assert.That(rig.Log.Entries).IsEmpty();
    }

    [Test]
    public async Task A_Replaced_Session_Ends_Quietly_On_Its_Disposed_Token()
    {
        // A connect edge during a retry wait disposes the old session's
        // source; the old run ends without an error, and an edge on the
        // disposed source never throws.
        var rig = New(connected: true);
        await rig.Catalog.StartAsync();
        var first = rig.Catalog.Session;
        await rig.Time.WaitForTimersCreatedAsync(1);

        rig.Client.Disconnect();
        rig.Client.Connect();
        rig.Client.Disconnect();
        await first;

        await Assert.That(first.IsCompletedSuccessfully).IsTrue();
        await Assert.That(rig.Log.Entries).IsEmpty();
        rig.Catalog.Dispose();
        await rig.Catalog.Session;
        await Assert.That(rig.Log.Entries).IsEmpty();
    }

    [Test]
    public async Task Dispose_Unsubscribes_From_Connection_Edges()
    {
        var rig = New(connected: false);
        await rig.Catalog.StartAsync();
        await rig.Catalog.Session;

        await Assert.That(rig.Client.HasConnectionListeners).IsTrue();
        rig.Catalog.Dispose();
        rig.Catalog.Dispose();
        rig.Client.Connect();

        await Assert.That(rig.Client.HasConnectionListeners).IsFalse();
        await Assert.That(rig.Api.Calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Edge_That_Makes_The_Page_Leave_Is_Not_Followed(bool connect)
    {
        var rig = New(connected: !connect, enabled: ["osm"]);
        // Told before the catalog, which the raise under way still calls.
        rig.Client.OnConnectionChanged += rig.Catalog.Dispose;
        await rig.Catalog.StartAsync();
        await rig.Catalog.Session;

        if (connect) rig.Client.Connect();
        else rig.Client.Disconnect();

        await Assert.That(rig.Api.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task Start_After_Dispose_Is_Inert()
    {
        // The page was left before its bootstrap reached the chart fetch.
        var rig = New(connected: false);
        rig.Catalog.Dispose();

        await rig.Catalog.StartAsync();
        rig.Client.Connect();

        await Assert.That(rig.Client.HasConnectionListeners).IsFalse();
        await Assert.That(rig.Api.Calls).IsEqualTo(0);
    }

    [Test]
    public async Task Start_Twice_Fetches_Once()
    {
        var rig = New(connected: false);

        await rig.Catalog.StartAsync();
        await rig.Catalog.StartAsync();
        await rig.Catalog.Session;

        await Assert.That(rig.Api.Calls).IsEqualTo(1);
    }

    // --- Built-ins changing ---

    [Test]
    public async Task Changed_Built_Ins_Are_Taken_Without_A_Fetch()
    {
        // The vector base map's address comes while the chart page is open.
        var rig = New(connected: true, enabled: ["sk-a"]);
        rig.Api.Answer(WithServer("sk-a"));
        await rig.Catalog.StartAsync();
        await Assert.That(rig.Changes.Count).IsEqualTo(1);

        rig.Api.ChangeBuiltIns([.. BuiltInCharts.All, BuiltInCharts.VectorBase(null)]);

        await Assert.That(string.Join(",", Ids(rig.Catalog.Charts))).IsEqualTo("osm,openseamap,osm-vector,sk-a");
        await Assert.That(rig.Changes.Count).IsEqualTo(2);
        await Assert.That(rig.Api.Calls).IsEqualTo(1);
        rig.Catalog.Dispose();
        await Assert.That(rig.Api.HasBuiltInsListeners).IsFalse();
    }

    [Test]
    public async Task Built_Ins_Changing_Before_The_First_List_Wait_For_It()
    {
        var rig = New(connected: true);
        var answer = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();

        rig.Api.ChangeBuiltIns([.. BuiltInCharts.All, BuiltInCharts.VectorBase(null)]);
        await Assert.That(rig.Catalog.Charts).IsEmpty();
        await Assert.That(start.IsCompleted).IsFalse();

        answer.SetResult(WithServer("sk-bahamas"));
        await start;
        rig.Catalog.Dispose();
    }

    [Test]
    public async Task A_Saved_Vector_Base_Map_That_Is_Switched_Off_Is_Not_Asked_For() =>
        await Assert.That(ChartCatalog.NeedsRefetch(true, BuiltIns(), new HashSet<string> { "osm-vector" }, new HashSet<string>()))
            .IsFalse();

    // --- News of charts (resources.charts.*) ---

    private static readonly ChartAnswer Failure = new() { Failed = true };

    private static async Task<Rig> Holding(params string[] ids)
    {
        var rig = New(connected: true, enabled: ["osm"]);
        rig.Api.Answer(WithServer(ids));
        await rig.Catalog.StartAsync();
        await rig.Catalog.Session;
        return rig;
    }

    /// <summary>Lets the wait numbered <paramref name="timer"/> end, and the server
    /// answer the fetch after it.</summary>
    private static async Task FetchAfter(Rig rig, int timer, TimeSpan wait, ChartAnswer answer)
    {
        rig.Api.Answer(answer);
        int calls = rig.Api.Calls;
        await rig.Time.AdvanceWhenArmedAsync(timer, wait);
        await rig.Api.WaitForCallsAsync(calls + 1);
    }

    private static Task Settled(Rig rig) => rig.Catalog.News.WaitAsync(TimeSpan.FromSeconds(10));

    [Test]
    public async Task News_Of_Several_Charts_Brings_Them_With_One_Fetch()
    {
        var rig = await Holding("sk-a");

        rig.Client.RaiseResourceDelta("charts", "sk-b", "{}");
        rig.Time.Advance(ChartCatalog.NewsDelay / 2);
        rig.Client.RaiseResourceDelta("charts", "sk-c", "{}");
        // Counted from the first news: a plugin that keeps telling would otherwise put it off for ever.
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay / 2, WithServer("sk-a", "sk-b", "sk-c"));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).IsEquivalentTo(Ids(WithServer("sk-a", "sk-b", "sk-c")));
        await Assert.That(rig.Api.Calls).IsEqualTo(2);
    }

    [Test]
    [Arguments("routes", "sk-a", "null")]
    [Arguments("charts", "osm", "null")]      // a built-in's id
    [Arguments("charts", "sk-a", "{}")]       // listed just so: only its forecast time is new
    [Arguments("charts", "sk-b", "7")]        // no chart Ona lists
    public async Task News_That_Changes_No_Chart_Fetches_Nothing(string type, string id, string json)
    {
        var rig = await Holding("sk-a");

        rig.Client.RaiseResourceDelta(type, id, json);

        await Assert.That(rig.Time.TimersCreated).IsEqualTo(0);
        await Assert.That(rig.Api.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task A_Changed_Chart_Is_Fetched()
    {
        var rig = await Holding("sk-a");
        var renamed = WithServer("sk-a");
        renamed[^1].Name = "Harbour";

        rig.Client.RaiseResourceDelta("charts", "sk-a", """{ "name": "Harbour" }""");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, renamed);
        await Settled(rig);

        await Assert.That(rig.Catalog.Charts[^1].Name).IsEqualTo("Harbour");
    }

    [Test]
    // sk-b is of another plugin that is still starting.
    [Arguments(new[] { "sk-a", "sk-b", "sk-c" }, new[] { "sk-c" }, new[] { "sk-c", "sk-b" })]
    [Arguments(new[] { "sk-a" }, new string[0], new string[0])]
    public async Task A_Chart_Told_To_Be_Gone_Goes_With_The_Second_List_That_Lacks_It(string[] held, string[] listed, string[] left)
    {
        var rig = await Holding(held);

        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, WithServer(listed));
        await rig.Time.WaitForTimerAsync(ChartCatalog.ConfirmDelay, 1);
        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-a");
        await FetchAfter(rig, 2, ChartCatalog.ConfirmDelay, WithServer(listed));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).IsEquivalentTo(Ids(WithServer(left)),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(1, true)]
    public async Task The_Second_List_Counts_From_A_Second_Short_Of_The_Wait(int millisecondsSooner, bool stays)
    {
        var rig = await Holding("sk-a", "sk-b");
        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, WithServer("sk-b"));
        await rig.Time.WaitForTimersCreatedAsync(2);

        rig.Time.Advance(ChartCatalog.ConfirmDelay - TimeSpan.FromSeconds(1) - TimeSpan.FromMilliseconds(millisecondsSooner));
        rig.Api.Answer(WithServer("sk-b"));
        rig.Client.Disconnect();
        rig.Client.Connect();
        await rig.Catalog.Session;

        await Assert.That(Ids(rig.Catalog.Charts).Contains("sk-a")).IsEqualTo(stays);
        rig.Catalog.Dispose();
    }

    [Test]
    public async Task A_Chart_That_Is_Not_Listed_Told_To_Be_Gone_Takes_One_List()
    {
        var rig = await Holding("sk-a");

        rig.Client.RaiseResourceDelta("charts", "sk-b", "null");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, WithServer("sk-a"));
        await Settled(rig);

        await Assert.That(rig.Api.Calls).IsEqualTo(2);
    }

    [Test]
    [Arguments(0)]   // old news, or another plugin has a chart of that id
    [Arguments(1)]   // its plugin started again
    public async Task A_Chart_Told_To_Be_Gone_That_A_List_Has_Stays(int listsWithout)
    {
        var rig = await Holding("sk-a", "sk-b");

        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        if (listsWithout == 1) await FetchAfter(rig, 1, ChartCatalog.NewsDelay, WithServer("sk-b"));
        await FetchAfter(rig, 1 + listsWithout, listsWithout == 0 ? ChartCatalog.NewsDelay : ChartCatalog.ConfirmDelay, WithServer("sk-a", "sk-b"));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-a");
        await Assert.That(rig.Api.Calls).IsEqualTo(2 + listsWithout);
    }

    [Test]
    public async Task A_Failed_Fetch_Takes_No_Chart_And_Is_Tried_Again()
    {
        var rig = await Holding("sk-a");

        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, Failure);
        for (int retry = 0; retry < ChartCatalog.RetrySchedule.Count; retry++)
            await FetchAfter(rig, 2 + retry, ChartCatalog.RetrySchedule[retry], Failure);
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-a");
        await Assert.That(rig.Api.Calls).IsEqualTo(2 + ChartCatalog.RetrySchedule.Count);
    }

    [Test]
    public async Task A_New_Chart_Comes_With_The_Fetch_After_A_Failed_One()
    {
        var rig = await Holding("sk-a");

        rig.Client.RaiseResourceDelta("charts", "sk-b", "{}");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, Failure);
        await FetchAfter(rig, 2, ChartCatalog.RetrySchedule[0], WithServer("sk-a", "sk-b"));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-b");
    }

    [Test]
    public async Task A_Chart_Told_To_Be_Gone_And_Then_Back_Stays()
    {
        var rig = await Holding("sk-a", "sk-b");

        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        rig.Client.RaiseResourceDelta("charts", "sk-a", "{}");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, WithServer("sk-b"));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-a");
    }

    [Test]
    public async Task News_While_A_Removal_Waits_Is_Fetched_At_Once()
    {
        var rig = await Holding("sk-a", "sk-b");
        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, WithServer("sk-b"));
        await rig.Time.WaitForTimersCreatedAsync(2);

        rig.Client.RaiseResourceDelta("charts", "sk-c", "{}");
        await FetchAfter(rig, 3, ChartCatalog.NewsDelay, WithServer("sk-b", "sk-c"));
        await rig.Time.WaitForTimersCreatedAsync(4);
        await Assert.That(Ids(rig.Catalog.Charts)).IsEquivalentTo(Ids(WithServer("sk-b", "sk-c", "sk-a")));
        await FetchAfter(rig, 4, ChartCatalog.ConfirmDelay, WithServer("sk-b", "sk-c"));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).IsEquivalentTo(Ids(WithServer("sk-b", "sk-c")));
    }

    [Test]
    public async Task A_List_Asked_For_Before_The_News_Does_Not_Settle_It()
    {
        var rig = await Holding("sk-a", "sk-b");
        var early = rig.Api.Hold();
        rig.Client.Disconnect();
        rig.Client.Connect();

        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        early.SetResult(WithServer("sk-a", "sk-b"));
        await rig.Catalog.Session;
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, WithServer("sk-b"));
        await FetchAfter(rig, 2, ChartCatalog.ConfirmDelay, WithServer("sk-b"));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).IsEquivalentTo(Ids(WithServer("sk-b")));
    }

    [Test]
    public async Task A_Chart_Told_To_Be_Gone_Goes_Though_A_Late_List_Of_Before_Brings_It()
    {
        var rig = New(connected: true, enabled: ["osm"]);
        var late = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();
        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, BuiltIns());
        await rig.Time.WaitForTimersCreatedAsync(2);

        late.SetResult(WithServer("sk-a"));
        await rig.Catalog.Session;
        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-a");
        await FetchAfter(rig, 2, ChartCatalog.ConfirmDelay, BuiltIns());
        await FetchAfter(rig, 3, ChartCatalog.ConfirmDelay, BuiltIns());
        await Settled(rig);
        await start;

        await Assert.That(Ids(rig.Catalog.Charts)).DoesNotContain("sk-a");
    }

    [Test]
    public async Task A_Removal_Whose_Fetches_All_Failed_Is_Settled_After_The_Next_Connect()
    {
        var rig = await Holding("sk-a", "sk-b");
        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, Failure);
        int timer = 2;
        foreach (var wait in ChartCatalog.RetrySchedule) await FetchAfter(rig, timer++, wait, Failure);
        await Settled(rig);

        rig.Api.Answer(WithServer("sk-b"));
        rig.Client.Disconnect();
        rig.Client.Connect();
        await rig.Catalog.Session;
        await FetchAfter(rig, timer++, ChartCatalog.NewsDelay, WithServer("sk-b"));
        await FetchAfter(rig, timer, ChartCatalog.ConfirmDelay, WithServer("sk-b"));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).IsEquivalentTo(Ids(WithServer("sk-b")));
    }

    [Test]
    public async Task A_Slow_Answer_Does_Not_Count_As_A_List_Asked_For_Later()
    {
        var rig = await Holding("sk-a", "sk-b");
        rig.Client.RaiseResourceDelta("charts", "sk-a", "null");
        await FetchAfter(rig, 1, ChartCatalog.NewsDelay, WithServer("sk-b"));
        await rig.Time.WaitForTimersCreatedAsync(2);

        rig.Time.Advance(ChartCatalog.ConfirmDelay - TimeSpan.FromSeconds(5));
        var slow = rig.Api.Hold();
        rig.Api.Hold();
        rig.Client.Disconnect();
        rig.Client.Connect();
        await rig.Time.AdvanceWhenArmedAsync(3, TimeSpan.FromSeconds(10));
        await rig.Api.WaitForCallsAsync(4);
        slow.SetResult(WithServer("sk-b"));
        await rig.Catalog.Session;

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-a");
        rig.Catalog.Dispose();
    }

    [Test]
    public async Task A_Chart_Changed_Back_While_A_List_Is_Out_Is_Fetched_Again()
    {
        var rig = await Holding("sk-a");
        var renamed = WithServer("sk-a");
        renamed[^1].Name = "Harbour";
        var answer = rig.Api.Hold();
        rig.Client.RaiseResourceDelta("charts", "sk-a", """{ "name": "Harbour" }""");
        await rig.Time.AdvanceWhenArmedAsync(1, ChartCatalog.NewsDelay);
        await rig.Api.WaitForCallsAsync(2);

        rig.Client.RaiseResourceDelta("charts", "sk-a", "{}");
        answer.SetResult(renamed);
        await FetchAfter(rig, 2, ChartCatalog.NewsDelay, WithServer("sk-a"));
        await Settled(rig);

        await Assert.That(rig.Catalog.Charts[^1].Name).IsEqualTo("sk-a");
    }

    [Test]
    public async Task News_After_Dispose_Or_Pending_Then_Fetches_Nothing()
    {
        var rig = await Holding("sk-a");
        rig.Client.RaiseResourceDelta("charts", "sk-b", "{}");

        rig.Catalog.Dispose();
        await Settled(rig);
        rig.Client.RaiseResourceDelta("charts", "sk-c", "{}");
        rig.Time.Advance(ChartCatalog.NewsDelay);

        await Assert.That(rig.Api.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task Dispose_During_A_Fetch_After_News_Is_No_Error()
    {
        var rig = await Holding("sk-a");
        var answer = rig.Api.Hold();
        rig.Client.RaiseResourceDelta("charts", "sk-b", "{}");
        await rig.Time.AdvanceWhenArmedAsync(1, ChartCatalog.NewsDelay);
        await rig.Api.WaitForCallsAsync(2);
        // As HttpClient does: the request ends while the token is being cancelled.
        var sent = rig.Api.Tokens[^1];
        using var _ = sent.Register(() => answer.TrySetCanceled(sent));

        rig.Catalog.Dispose();
        await Settled(rig);

        await Assert.That(rig.Levels).DoesNotContain(LogLevel.Error);
    }

    [Test]
    public async Task News_Whose_Fetch_Throws_Is_Logged_And_The_Next_Is_Heard()
    {
        var rig = await Holding("sk-a");
        rig.Client.RaiseResourceDelta("charts", "sk-b", "{}");
        rig.Api.Throw(new InvalidOperationException("a bug"));
        await rig.Time.AdvanceWhenArmedAsync(1, ChartCatalog.NewsDelay);
        await Settled(rig);
        await Assert.That(rig.Levels).Contains(LogLevel.Error);

        rig.Client.RaiseResourceDelta("charts", "sk-b", "{}");
        await FetchAfter(rig, 2, ChartCatalog.NewsDelay, WithServer("sk-a", "sk-b"));
        await Settled(rig);

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-b");
    }
}
