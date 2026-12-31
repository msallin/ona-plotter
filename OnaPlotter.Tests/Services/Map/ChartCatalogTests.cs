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
        private readonly Queue<Task<List<SignalkChart>>> _answers = new();
        private readonly List<(int Target, TaskCompletionSource Signal)> _waiters = [];
        private int _calls;

        public int Calls { get { lock (_gate) return _calls; } }
        public List<CancellationToken> Tokens { get; } = [];

        public void Answer(List<SignalkChart> charts)
        {
            lock (_gate) _answers.Enqueue(Task.FromResult(charts));
        }

        /// <summary>Scripts a fetch that throws (a bug: ChartApi only
        /// throws on cancellation).</summary>
        public void Throw(Exception ex)
        {
            lock (_gate) _answers.Enqueue(Task.FromException<List<SignalkChart>>(ex));
        }

        /// <summary>Scripts an answer the test completes later.</summary>
        public TaskCompletionSource<List<SignalkChart>> Hold()
        {
            var answer = new TaskCompletionSource<List<SignalkChart>>();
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

        public Task<List<SignalkChart>> GetAllAsync(CancellationToken ct = default)
        {
            Task<List<SignalkChart>> answer;
            List<TaskCompletionSource> ready = [];
            lock (_gate)
            {
                _calls++;
                Tokens.Add(ct);
                answer = _answers.Count > 0 ? _answers.Dequeue() : Task.FromResult(BuiltIns());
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

    private static List<SignalkChart> BuiltIns() => [.. BuiltInCharts.All];

    private static List<SignalkChart> WithServer(params string[] ids) =>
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
        // The boot fetch (sent first) answers late with A; the connect
        // edge's fetch (sent second) already listed A and B. B stays.
        var rig = New(connected: false, enabled: ["sk-a", "sk-b"]);
        var bootAnswer = rig.Api.Hold();
        var start = rig.Catalog.StartAsync();
        rig.Api.Answer(WithServer("sk-a", "sk-b"));
        rig.Client.Connect();
        await rig.Catalog.Session;
        await start;

        bootAnswer.SetResult(WithServer("sk-a"));

        await Assert.That(Ids(rig.Catalog.Charts)).Contains("sk-b");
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
}
