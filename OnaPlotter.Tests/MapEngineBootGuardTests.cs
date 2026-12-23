using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Js;
using OnaPlotter.Tests.Engine;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the rollback rule for a chart engine that keeps failing: a
/// persisted non-Leaflet engine counts boots until its first frame, two
/// boots without one revert to Leaflet with a pinned toast, the error
/// bar's rollback override persists Leaflet at once, every plain
/// override (Leaflet included) touches nothing, and a plain Leaflet boot
/// writes nothing.
/// </summary>
public class MapEngineBootGuardTests
{
    private static readonly MapEngineOverride Rollback = new(MapEngineKind.Leaflet, Rollback: true);

    private static (MapEngineBootGuard Guard, FakeSettings Settings, FakeToastService Toasts, RecordingLogger<MapEngineBootGuardTests> Log)
        Make(MapEngineKind persisted = MapEngineKind.Leaflet, int attempts = 0, FakePageVisibility? page = null, TimeProvider? time = null)
    {
        var settings = new FakeSettings { MapEngine = persisted, MapEngineBootAttempts = attempts };
        var toasts = new FakeToastService();
        var log = new RecordingLogger<MapEngineBootGuardTests>();
        return (new MapEngineBootGuard(settings, toasts, log, page, time ?? new FakeTimeProvider()), settings, toasts, log);
    }

    [Test]
    public async Task Plain_Leaflet_Boot_Writes_Nothing()
    {
        var (guard, settings, toasts, _) = Make();

        var decision = await guard.BeginAsync(null);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, false));
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Persisted_Engine_Counts_The_Boot_Before_It_Starts()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 0);

        var decision = await guard.BeginAsync(null);

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task A_Settled_Engine_Clears_The_Counter()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(null);
        await guard.RecordSettledAsync(decision);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
    }

    [Test]
    public async Task Two_Boots_Without_A_First_Frame_Revert_To_Leaflet_On_The_Third()
    {
        // The helm's iPad: the engine crashes the page twice, the third
        // launch comes up on Leaflet with a pinned explanation.
        var (guard, settings, toasts, log) = Make(MapEngineKind.Gl);

        var first = await guard.BeginAsync(null);
        var second = await Relaunched().BeginAsync(null);
        var third = await Relaunched().BeginAsync(null);

        MapEngineBootGuard Relaunched() => new(settings, toasts, log, null, new FakeTimeProvider());

        await Assert.That(first.Requested).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(second.Requested).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(third).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, false));
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEquivalentTo(new[] { (ToastLevel.Warning, MapEngineBootGuard.RevertedMessage) });
        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(int.MaxValue)]
    public async Task Counter_At_Or_Past_The_Limit_Reverts(int attempts)
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts);

        var decision = await guard.BeginAsync(null);

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
    }

    [Test]
    public async Task One_Failed_Boot_Does_Not_Revert()
    {
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(null);

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(2);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Override_Is_Used_And_Leaves_The_Counter_And_Setting_Alone()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Leaflet, attempts: 0);

        var decision = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Gl));
        await guard.RecordSettledAsync(decision);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Gl, true));
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Override_Bypasses_A_Due_Revert()
    {
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts: 2);

        var decision = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Gl));

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Error_Page_Leaflet_Link_After_A_Failed_Boot_Makes_Leaflet_The_Setting()
    {
        // GL crashed once (counter 1); the helm taps "Chart: use Leaflet"
        // on the error bar, which boots ?mapEngine=leaflet&rollback=1. The rollback
        // is persisted before the chart starts, so it holds even if this
        // page dies too.
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(Rollback);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, true));
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
    }

    [Test]
    public async Task Rollback_With_A_Clean_Counter_Persists_Leaflet()
    {
        // The counter is 0 (GL drew before, then kept crashing later in
        // the session): the link must still roll back.
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 0);

        await guard.BeginAsync(Rollback);

        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(1);
    }

    [Test]
    public async Task Rollback_On_A_Leaflet_Setting_Writes_Only_The_Stale_Counter()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Leaflet, attempts: 1);

        var decision = await guard.BeginAsync(Rollback);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(1);
    }

    [Test]
    public async Task Plain_Leaflet_Override_Lasts_One_Boot_And_Writes_Nothing()
    {
        // A bench or Playwright run on ?mapEngine=leaflet over a persisted
        // GL, even with GL's counter due: Leaflet for this boot only.
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Leaflet));

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, true));
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Back_To_A_Leaflet_Override_After_Picking_GL_Keeps_GL()
    {
        // The helm rolled back, later picked GL in Settings (counter
        // cleared, GL stored), then pressed Back onto the old Leaflet
        // address: the factory dropped the rollback flag from it, so it
        // is a plain override now and GL stays the setting.
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 0);

        await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Leaflet));
        var next = await guard.BeginAsync(null);

        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(next.Requested).IsEqualTo(MapEngineKind.Gl);
    }

    [Test]
    public async Task Plain_Leaflet_Boot_Ignores_A_Stale_Counter()
    {
        // The counter is only read while another engine is persisted, and
        // the Settings picker clears it before switching to one.
        var (guard, settings, _, _) = Make(MapEngineKind.Leaflet, attempts: 1);

        var decision = await guard.BeginAsync(null);

        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Abandon_Takes_Back_A_Counted_Attempt()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(null);
        await guard.AbandonAsync(decision);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task Abandon_Of_An_Uncounted_Boot_Writes_Nothing()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 1);

        await guard.AbandonAsync(null);
        await guard.AbandonAsync(new MapEngineBootDecision(MapEngineKind.Leaflet, false));
        await guard.AbandonAsync(new MapEngineBootDecision(MapEngineKind.Gl, true));

        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Abandon_Never_Drives_The_Counter_Negative()
    {
        // The helm picked an engine in Settings meanwhile, which clears it.
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 0);
        var decision = await guard.BeginAsync(null);
        await settings.SetMapEngineBootAttemptsAsync(0);

        await guard.AbandonAsync(decision);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
    }

    [Test]
    public async Task Revert_Persists_Leaflet_Without_A_Settings_FanOut()
    {
        var kv = new MemoryKv();
        var settings = new OnaPlotter.Services.AppSettingsService(kv);
        await settings.InitializeAsync();
        await settings.SetMapEngineAsync(MapEngineKind.Gl);
        await settings.SetMapEngineBootAttemptsAsync(MapEngineBootGuard.MaxFailedBoots);
        int notified = 0;
        settings.OnSettingsChanged += () => notified++;
        var guard = new MapEngineBootGuard(settings, new FakeToastService(), new RecordingLogger<MapEngineBootGuardTests>(), null, new FakeTimeProvider());

        var decision = await guard.BeginAsync(null);

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(await kv.GetAsync(OnaPlotter.Services.SettingKeys.MapEngine)).IsNull();
        await Assert.That(notified).IsEqualTo(0);
    }

    private sealed class MemoryKv : OnaPlotter.Services.IKeyValueStore
    {
        private readonly Dictionary<string, string> _d = [];
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult(_d.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value, CancellationToken ct = default)
        { _d[key] = value; return Task.CompletedTask; }
        public Task RemoveAsync(string key, CancellationToken ct = default)
        { _d.Remove(key); return Task.CompletedTask; }
    }

    [Test]
    public async Task A_Failure_To_Record_The_Good_Boot_Is_Logged_Not_Thrown()
    {
        var settings = new ThrowingSettings();
        var log = new RecordingLogger<MapEngineBootGuardTests>();
        var guard = new MapEngineBootGuard(settings, new FakeToastService(), log, null, new FakeTimeProvider());
        var decision = await guard.BeginAsync(null);
        settings.Throws = true;

        await guard.RecordSettledAsync(decision);

        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }

    private sealed class ThrowingSettings : OnaPlotter.Services.Settings.IMapEngineSettings
    {
        public bool Throws { get; set; }
        public MapEngineKind MapEngine => MapEngineKind.Gl;
        public int MapEngineBootAttempts => 1;
        public Task SetMapEngineAsync(MapEngineKind value) => throw new InvalidOperationException("storage");
        public Task SetMapEngineQuietAsync(MapEngineKind value) => throw new InvalidOperationException("storage");
        public Task<bool> SetMapEngineBootAttemptsAsync(int value) =>
            Throws ? throw new InvalidOperationException("storage") : Task.FromResult(true);
    }

    [Test]
    [Arguments(MapEngineKind.Leaflet)]
    [Arguments(MapEngineKind.Gl)]
    public async Task A_Gl_Override_That_Fails_Changes_No_Setting(MapEngineKind persisted)
    {
        var (guard, settings, toasts, _) = Make(persisted, attempts: 1);

        var decision = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Gl));
        await guard.RecordFailureAsync(decision);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Gl, FromOverride: true));
        await Assert.That(settings.MapEngine).IsEqualTo(persisted);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Boot_That_Cannot_Be_Counted_Is_Leaflet_And_Says_So()
    {
        // Uncounted, a boot that kills the page would repeat for good.
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl);
        settings.StorageFull = true;

        var decision = await guard.BeginAsync(null);

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(toasts.Shown).IsEquivalentTo(new[] { (ToastLevel.Warning, MapEngineBootGuard.NotCountedMessage) });
    }

    // --- The page's visibility -----------------------------------------

    private static readonly TimeSpan Soon = MapEngineBootAttempt.ForgiveTime - TimeSpan.FromMilliseconds(1);

    [Test]
    public async Task Tabs_Opened_In_The_Background_And_Closed_Unseen_Are_No_Failed_Boots()
    {
        var time = new FakeTimeProvider();
        var (_, settings, toasts, _) = Make(MapEngineKind.Gl);
        for (int tab = 0; tab < 3; tab++)
        {
            var guard = new MapEngineBootGuard(settings, toasts, new RecordingLogger<MapEngineBootGuardTests>(),
                new FakePageVisibility { Initially = true }, time);
            var decision = await guard.BeginAsync(null);
            time.Advance(TimeSpan.FromMinutes(1));
            await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Gl);
        }

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Background_Tab_Counts_Once_It_Is_Shown()
    {
        var page = new FakePageVisibility { Initially = true };
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, page: page);
        await guard.BeginAsync(null);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);

        page.OnHidden!(false);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task A_Reload_Right_After_The_Page_Was_Shown_Is_Forgiven_And_A_Later_One_Counts()
    {
        var time = new FakeTimeProvider();
        var page = new FakePageVisibility { Initially = false };
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, page: page, time: time);
        await guard.BeginAsync(null);

        time.Advance(Soon);
        page.OnHidden!(true);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);

        // Back in view it counts anew, from that moment.
        time.Advance(TimeSpan.FromMinutes(1));
        page.OnHidden!(false);
        time.Advance(MapEngineBootAttempt.ForgiveTime);
        page.OnHidden!(true);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
        await Assert.That(page.Stopped).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Hiding_The_Page_Changes_Nothing_Once_The_Outcome_Is_Known(bool settled)
    {
        // Settled, or Leaflet standing in for an engine that did not start.
        var page = new FakePageVisibility { Initially = false };
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, page: page);
        var decision = await guard.BeginAsync(null);
        if (settled) await guard.RecordSettledAsync(decision);
        else guard.KeepAttempt(decision);

        page.OnHidden!(true);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(settled ? 0 : 1);
    }

    [Test]
    public async Task A_Page_That_Reports_No_Visibility_Counts_As_Shown()
    {
        var time = new FakeTimeProvider();
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, page: new FakePageVisibility(), time: time);

        var begin = guard.BeginAsync(null);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        time.Advance(MapEngineBootAttempt.FirstReportWait);
        await begin.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task Pages_Opened_While_The_First_Report_Is_Awaited_Count_Once_Together(int attempts)
    {
        var time = new FakeTimeProvider();
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts, new FakePageVisibility(), time);

        Task<MapEngineBootDecision>[] begins = [guard.BeginAsync(null), guard.BeginAsync(null), guard.BeginAsync(null)];
        time.Advance(MapEngineBootAttempt.FirstReportWait);
        var decisions = await Task.WhenAll(begins).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(decisions.All(d => d.Requested == MapEngineKind.Gl)).IsTrue();
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(attempts + 1);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Page_Left_While_Its_Boot_Is_Being_Stored_Does_Not_Count()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl);
        var stored = new TaskCompletionSource<bool>();
        settings.BootAttemptsAnswer = stored.Task;
        var left = guard.BeginAsync(null);
        settings.BootAttemptsAnswer = Task.FromResult(true);

        await guard.BeginAsync(null);
        stored.SetResult(true);
        await left.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
    }
}
