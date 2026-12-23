using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the rollback rule for a chart engine that keeps failing: a
/// persisted non-Leaflet engine counts boots until its first frame, two
/// boots without one revert to Leaflet with a pinned toast, the error
/// bar's rollback override persists Leaflet at once, every plain
/// override (Leaflet included) touches nothing, and a plain Leaflet boot
/// writes nothing. A page the engine does not run on boots Leaflet and
/// neither counts nor reverts.
/// </summary>
public class MapEngineBootGuardTests
{
    private static readonly MapEngineOverride Rollback = new(MapEngineKind.Leaflet, Rollback: true);

    // A page GL runs on, so the counting rules apply to it.
    private const MapEnginePage Page = MapEnginePage.History;

    private static (MapEngineBootGuard Guard, FakeSettings Settings, FakeToastService Toasts, RecordingLogger<MapEngineBootGuardTests> Log)
        Make(MapEngineKind persisted = MapEngineKind.Leaflet, int attempts = 0)
    {
        var settings = new FakeSettings { MapEngine = persisted, MapEngineBootAttempts = attempts };
        var toasts = new FakeToastService();
        var log = new RecordingLogger<MapEngineBootGuardTests>();
        return (new MapEngineBootGuard(settings, toasts, log), settings, toasts, log);
    }

    [Test]
    public async Task Plain_Leaflet_Boot_Writes_Nothing()
    {
        var (guard, settings, toasts, _) = Make();

        var decision = await guard.BeginAsync(null, Page);
        await guard.RecordFirstFrameAsync(decision, MapEngineKind.Leaflet);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, false, false));
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Persisted_Engine_Counts_The_Boot_Before_It_Starts()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 0);

        var decision = await guard.BeginAsync(null, Page);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Gl, false, true));
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task First_Frame_Clears_The_Counter()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(null, Page);
        await guard.RecordFirstFrameAsync(decision, MapEngineKind.Gl);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
    }

    [Test]
    public async Task Two_Boots_Without_A_First_Frame_Revert_To_Leaflet_On_The_Third()
    {
        // The helm's iPad: the engine crashes the page twice, the third
        // launch comes up on Leaflet with a pinned explanation.
        var (guard, settings, toasts, log) = Make(MapEngineKind.Gl);

        var first = await guard.BeginAsync(null, Page);
        var second = await guard.BeginAsync(null, Page);
        var third = await guard.BeginAsync(null, Page);

        await Assert.That(first.Requested).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(second.Requested).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(third).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, false, false));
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

        var decision = await guard.BeginAsync(null, Page);

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
    }

    [Test]
    public async Task One_Failed_Boot_Does_Not_Revert()
    {
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(null, Page);

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(2);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Override_Is_Used_And_Leaves_The_Counter_And_Setting_Alone()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Leaflet, attempts: 0);

        var decision = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Gl), Page);
        await guard.RecordFirstFrameAsync(decision, MapEngineKind.Gl);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Gl, true, false));
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Override_Bypasses_A_Due_Revert()
    {
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts: 2);

        var decision = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Gl), Page);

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

        var decision = await guard.BeginAsync(Rollback, Page);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, true, false));
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
    }

    [Test]
    public async Task Rollback_With_A_Clean_Counter_Persists_Leaflet()
    {
        // The counter is 0 (GL drew before, then kept crashing later in
        // the session): the link must still roll back.
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 0);

        await guard.BeginAsync(Rollback, Page);

        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(1);
    }

    [Test]
    public async Task Rollback_On_A_Leaflet_Setting_Writes_Only_The_Stale_Counter()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Leaflet, attempts: 1);

        var decision = await guard.BeginAsync(Rollback, Page);
        await guard.RecordFirstFrameAsync(decision, MapEngineKind.Leaflet);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(1);
    }

    [Test]
    public async Task Plain_Leaflet_Override_Lasts_One_Boot_And_Writes_Nothing()
    {
        // A bench or Playwright run on ?mapEngine=leaflet over a persisted
        // GL, even with GL's counter due: Leaflet for this boot only.
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Leaflet), Page);
        await guard.RecordFirstFrameAsync(decision, MapEngineKind.Leaflet);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, true, false));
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

        await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Leaflet), Page);
        var next = await guard.BeginAsync(null, Page);

        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(next.Requested).IsEqualTo(MapEngineKind.Gl);
    }

    [Test]
    public async Task Plain_Leaflet_Boot_Ignores_A_Stale_Counter()
    {
        // The counter is only read while another engine is persisted, and
        // the Settings picker clears it before switching to one.
        var (guard, settings, _, _) = Make(MapEngineKind.Leaflet, attempts: 1);

        var decision = await guard.BeginAsync(null, Page);
        await guard.RecordFirstFrameAsync(decision, MapEngineKind.Leaflet);

        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Fallback_Session_Keeps_The_Failed_Boot_Counted()
    {
        // GL failed to start and the factory fell back to Leaflet: the
        // Leaflet first frame must not clear GL's counter, or a broken
        // engine would never be reverted.
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 0);

        var decision = await guard.BeginAsync(null, Page);
        await guard.RecordFirstFrameAsync(decision, MapEngineKind.Leaflet);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
    }

    [Test]
    public async Task Abandon_Takes_Back_A_Counted_Attempt()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 1);

        var decision = await guard.BeginAsync(null, Page);
        await guard.AbandonAsync(decision);

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task Abandon_Of_An_Uncounted_Boot_Writes_Nothing()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 1);

        await guard.AbandonAsync(null);
        await guard.AbandonAsync(new MapEngineBootDecision(MapEngineKind.Leaflet, false, false));
        await guard.AbandonAsync(new MapEngineBootDecision(MapEngineKind.Gl, true, false));

        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Abandon_Never_Drives_The_Counter_Negative()
    {
        var (guard, settings, _, _) = Make(MapEngineKind.Gl, attempts: 0);

        await guard.AbandonAsync(new MapEngineBootDecision(MapEngineKind.Gl, false, true));

        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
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
        var guard = new MapEngineBootGuard(settings, new FakeToastService(), new RecordingLogger<MapEngineBootGuardTests>());

        var decision = await guard.BeginAsync(null, Page);

        await Assert.That(decision.Requested).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(await kv.GetAsync(OnaPlotter.Services.SettingKeys.MapEngine)).IsEqualTo("leaflet");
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
    public async Task First_Frame_Bookkeeping_Failure_Is_Logged_Not_Thrown()
    {
        var settings = new ThrowingSettings();
        var log = new RecordingLogger<MapEngineBootGuardTests>();
        var guard = new MapEngineBootGuard(settings, new FakeToastService(), log);

        await guard.RecordFirstFrameAsync(new MapEngineBootDecision(MapEngineKind.Gl, false, true), MapEngineKind.Gl);

        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
    }

    private sealed class ThrowingSettings : OnaPlotter.Services.Settings.IMapEngineSettings
    {
        public MapEngineKind MapEngine => MapEngineKind.Gl;
        public int MapEngineBootAttempts => 1;
        public Task SetMapEngineAsync(MapEngineKind value) => throw new InvalidOperationException("storage");
        public Task SetMapEngineQuietAsync(MapEngineKind value) => throw new InvalidOperationException("storage");
        public Task SetMapEngineBootAttemptsAsync(int value) => throw new InvalidOperationException("storage");
    }

    [Test]
    public async Task A_Page_The_Engine_Does_Not_Run_On_Boots_Leaflet_And_Counts_Nothing()
    {
        // GL chosen for History, the helm opens the chart: Leaflet there,
        // and two chart visits must not revert GL on History.
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts: 0);

        var first = await guard.BeginAsync(null, MapEnginePage.Chart);
        var second = await guard.BeginAsync(null, MapEnginePage.Chart);
        var third = await guard.BeginAsync(null, MapEnginePage.Chart);

        await Assert.That(third).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, false, false));
        await Assert.That(first).IsEqualTo(second);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Due_Revert_Waits_For_A_Page_The_Engine_Runs_On()
    {
        var (guard, settings, toasts, _) = Make(MapEngineKind.Gl, attempts: MapEngineBootGuard.MaxFailedBoots);

        var chart = await guard.BeginAsync(null, MapEnginePage.Chart);
        await Assert.That(chart.Requested).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(toasts.Shown).IsEmpty();

        var history = await guard.BeginAsync(null, MapEnginePage.History);
        await Assert.That(history.Requested).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
    }

    [Test]
    [Arguments(MapEngineKind.MapLibre, MapEnginePage.Chart)]
    [Arguments(MapEngineKind.MapLibre, MapEnginePage.History)]
    public async Task An_Override_For_An_Engine_Not_On_This_Page_Boots_Leaflet(MapEngineKind kind, MapEnginePage page)
    {
        var (guard, settings, _, _) = Make();

        var decision = await guard.BeginAsync(new MapEngineOverride(kind), page);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, true, false));
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    [Arguments(MapEngineKind.Leaflet)]
    [Arguments(MapEngineKind.Gl)]
    public async Task A_Gl_Override_Boots_Gl_On_The_Chart_Uncounted_Over_Any_Setting(MapEngineKind persisted)
    {
        // ?mapEngine=gl on /map: one boot of the GL chart, never saved and
        // never counted, whatever the helm chose.
        var (guard, settings, toasts, _) = Make(persisted, attempts: 1);

        var decision = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Gl), MapEnginePage.Chart);

        await Assert.That(decision).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Gl, FromOverride: true, CountsAttempt: false));
        await Assert.That(settings.MapEngine).IsEqualTo(persisted);
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Saved_Gl_Choice_Boots_Leaflet_On_The_Chart_And_Gl_On_History()
    {
        // GL is History only until the chart layers are on it: the chart
        // stays Leaflet, uncounted, and History boots GL, counted.
        var (guard, settings, _, _) = Make(MapEngineKind.Gl);

        var chart = await guard.BeginAsync(null, MapEnginePage.Chart);
        await Assert.That(chart).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Leaflet, FromOverride: false, CountsAttempt: false));
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(0);

        var history = await guard.BeginAsync(null, MapEnginePage.History);
        await Assert.That(history).IsEqualTo(new MapEngineBootDecision(MapEngineKind.Gl, FromOverride: false, CountsAttempt: true));
        await Assert.That(settings.MapEngineBootAttempts).IsEqualTo(1);
        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
    }

    [Test]
    public async Task A_Gl_Override_On_The_Chart_That_Fails_Leaves_The_Next_Chart_Boot_On_Leaflet()
    {
        // BK-A2's rule for a failure after the start: an override persists
        // nothing, and the next plain chart boot is Leaflet whatever was
        // saved, because a saved GL does not draw the chart.
        var (guard, settings, _, _) = Make(MapEngineKind.Gl);
        var gl = await guard.BeginAsync(new MapEngineOverride(MapEngineKind.Gl), MapEnginePage.Chart);

        await guard.RecordFailureAsync(gl);
        var next = await guard.BeginAsync(null, MapEnginePage.Chart);

        await Assert.That(settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(next.Requested).IsEqualTo(MapEngineKind.Leaflet);
    }
}
