using OnaPlotter.Utilities;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="PageCalls{TPage}"/>: calls start in the order posted, never wait for
/// an earlier one to finish (a page call
/// awaiting the network holds back nothing), log a failure, and stop at
/// <see cref="PageCalls{TPage}.Close"/>.
/// </summary>
public class PageCallsTests
{
    // A page whose key call hangs until released.
    private sealed class SlowPage : IMapPageCallbacks
    {
        public List<string> Started { get; } = [];
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnMapBoundsChanged(double west, double south, double east, double north, double centerLat,
            double centerLon, double zoom) => Add("bounds");

        public Task SetFollowWaiting(bool value) => Task.CompletedTask;
        public Task OnChartNotice(OnaPlotter.Engine.Charts.ChartNotice notice) => Task.CompletedTask;

        public Task SetFollowFromMap(bool value)
        {
            Add($"follow {value}");
            if (value) throw new InvalidOperationException("the page threw");
            return Task.CompletedTask;
        }

        public Task OnMapContextMenu(double lat, double lon, double px, double py, double mapHeight, double metersPerPixel)
        {
            Add("menu");
            return Task.CompletedTask;
        }

        public void OnDismissContextMenu() => Add("dismiss");

        public Task OnKeyShortcut(string key)
        {
            Add($"key {key}");
            return Release.Task;
        }

        // Not posted by these tests.
        public void OnShowColregsHelp() { }
        public Task OnToggleBuddy(string context, string? mmsi, string? name, bool currentlyBuddy) => Task.CompletedTask;
        public Task OnSnoozeVessel(string context, string? name) => Task.CompletedTask;
        public Task OnUnsnoozeVessel(string context, string? name) => Task.CompletedTask;
        public Task DeleteWaypoint(string id) => Task.CompletedTask;
        public Task NavigateToWaypointById(string id) => Task.CompletedTask;
        public Task WaypointEdit(string id) => Task.CompletedTask;
        public Task WaypointShare(string id) => Task.CompletedTask;
        public Task DeleteNote(string id) => Task.CompletedTask;
        public Task NavigateToNoteById(string id) => Task.CompletedTask;
        public Task NoteEdit(string id) => Task.CompletedTask;
        public Task NoteShare(string id) => Task.CompletedTask;
        public Task DeleteRegion(string id) => Task.CompletedTask;
        public Task EditRegion(string id) => Task.CompletedTask;
        public Task NavigateRouteById(string id) => Task.CompletedTask;
        public Task StartRouteAt(PressedSavedWaypoint waypoint) => Task.CompletedTask;
        public PressedSavedWaypoint? NearestRouteWaypoint(string id) => null;
        public bool IsTemporaryRoute(string id) => false;
        public void ShowRoutePoints(string id) { }
        public PointProgress ProgressTo(string routeId, int pointIndex) => default;
        public Task DeleteRouteById(string id, bool isTemporary) => Task.CompletedTask;
        public Task EditRouteById(string id) => Task.CompletedTask;
        public Task StopRouteNavigation() => Task.CompletedTask;
        public Task JumpToRouteWaypoint(string routeId, int pointIndex) => Task.CompletedTask;

        /// <summary>Set once <see cref="Expected"/> calls have started.</summary>
        public TaskCompletionSource AllStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Expected { get; init; } = int.MaxValue;

        private void Add(string call)
        {
            lock (Started)
            {
                Started.Add(call);
                if (Started.Count == Expected) AllStarted.TrySetResult();
            }
        }
    }

    [Test]
    public async Task Calls_Start_In_Order_After_The_Caller_And_A_Hung_One_Holds_Back_None()
    {
        var page = new SlowPage { Expected = 22 };
        var log = new RecordingLogger<PageCallsTests>();
        var calls = new PageCalls<IMapPageCallbacks>(page, log, "[map]");

        calls.Post(static (p, k) => p.OnKeyShortcut(k), "m", "key");
        calls.Post(static (p, v) => p.SetFollowFromMap(v), false, "follow");
        for (int i = 0; i < 20; i++)
            calls.Post(static (p, _) => p.OnMapContextMenu(0, 0, 0, 0, 0, 0), 0, "menu");

        // Everything after the hung key call starts while it hangs.
        await page.AllStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        string[] started;
        lock (page.Started) started = [.. page.Started];
        await Assert.That(started[0]).IsEqualTo("key m");
        await Assert.That(started[1]).IsEqualTo("follow False");
        var run = calls.Run;
        await Assert.That(run.IsCompleted).IsFalse();
        page.Release.SetResult();
        await run;
    }

    [Test]
    public async Task A_Call_That_Throws_Is_Logged_And_Close_Stops_The_Rest()
    {
        var page = new SlowPage();
        var log = new RecordingLogger<PageCallsTests>();
        var calls = new PageCalls<IMapPageCallbacks>(page, log, "[map]");

        calls.Post(static (p, v) => p.SetFollowFromMap(v), true, "follow");
        await calls.Run;
        // Closed before the posted call's turn, as within one frame.
        var before = SynchronizationContext.Current;
        var held = new MapPopupLayerTests.HeldContext();
        SynchronizationContext.SetSynchronizationContext(held);
        try
        {
            calls.Post(static (p, _) => p.OnMapContextMenu(0, 0, 0, 0, 0, 0), 0, "menu");
            calls.Close();
            calls.Post(static (p, _) => p.OnMapContextMenu(0, 0, 0, 0, 0, 0), 0, "menu");
            held.RunAll();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
        await calls.Run;

        await Assert.That(page.Started).IsEquivalentTo(["follow True"]);
        await Assert.That(log.Entries.Single(e => e.Level == LogLevel.Error).Message).Contains("[map] the page's follow failed");
    }

    [Test]
    public async Task A_Page_Going_Away_Is_No_Failure_And_Later_Calls_Still_Start()
    {
        var page = new SlowPage();
        var log = new RecordingLogger<PageCallsTests>();
        var calls = new PageCalls<IMapPageCallbacks>(page, log, "[map]");

        foreach (Exception gone in new Exception[]
            { new ObjectDisposedException("page"), new Microsoft.JSInterop.JSDisconnectedException("gone"), new OperationCanceledException() })
            calls.Post(static (_, ex) => Task.FromException(ex), gone, "key");
        calls.Post(static (p, v) => p.SetFollowFromMap(v), false, "follow");
        await calls.Run;

        await Assert.That(page.Started).IsEquivalentTo(["follow False"]);
        await Assert.That(log.Entries).IsEmpty();
    }
}
