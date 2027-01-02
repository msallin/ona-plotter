using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="CollisionAlertsPauseService"/>: Harbour mode pauses the
/// server's Collision Alerts plugin only while it is in use and active,
/// resumes only a pause this plotter set, never resumes a pause found on
/// startup, toasts every failure and tells the helm when the plugin resumes
/// under Harbour mode.
/// </summary>
public class CollisionAlertsPauseServiceTests
{
    private sealed class FakeApi : ICollisionAlertsApi
    {
        public List<bool> Calls { get; } = [];
        public ApiResult Result { get; set; } = ApiResult.Ok;
        public Exception? Throws { get; set; }
        /// <summary>When set, the next PUT waits for it.</summary>
        public TaskCompletionSource<ApiResult>? Hold { get; set; }

        public Task<ApiResult> SetPausedAsync(bool paused, CancellationToken ct = default)
        {
            Calls.Add(paused);
            if (Throws is not null) throw Throws;
            if (Hold is { } hold)
            {
                Hold = null;
                return hold.Task;
            }
            return Task.FromResult(Result);
        }
    }

    private sealed class Rig
    {
        public FakeCollisionAlertSource Source { get; } = new() { Presence = CollisionAlertsPresence.Active };
        public FakeApi Api { get; } = new();
        public FakeSignalkClient Client { get; } = new();
        public FakeSettings Settings { get; } = new();
        public FakeToastService Toasts { get; } = new();
        public int ChangedCount;
        private CollisionAlertsPauseService? _service;

        public CollisionAlertsPauseService Service
        {
            get
            {
                if (_service is null)
                {
                    _service = new CollisionAlertsPauseService(Source, Api, Client, Settings, Toasts,
                        NullLogger<CollisionAlertsPauseService>.Instance);
                    _service.Changed += () => ChangedCount++;
                }
                return _service;
            }
        }

        public Rig() => Client.Connect();

        /// <summary>The plugin publishes its pause flag.</summary>
        public void Paused(int value)
        {
            Client.Data.Apply("navigation.collisionAlerts.paused", (double)value);
            Client.RaiseDataChanged();
        }

        /// <summary>The link goes and comes back, to a server that has said
        /// nothing yet.</summary>
        public void Reconnect()
        {
            Client.Data.EndConnection();
            Client.Disconnect();
            Client.Connect();
        }

        public async Task HarborAsync(bool on)
        {
            Settings.HarborMode = on;
            await Service.HarborModeChangedAsync(on);
        }
    }

    // --- Harbour on ----------------------------------------------------

    [Test]
    public async Task HarborOn_PluginActive_Pauses()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
        await Assert.That(r.Toasts.Shown).IsEmpty();
    }

    [Test]
    [Arguments(CollisionAlertsPresence.Absent)]
    [Arguments(CollisionAlertsPresence.Stale)]
    [Arguments(CollisionAlertsPresence.Quiet)]
    public async Task HarborOn_PluginNotActive_LeavesItAlone(CollisionAlertsPresence presence)
    {
        // Not installed, not reporting, or already quiet (paused by
        // someone else, inside a silent region, moored): nothing to pause.
        var r = new Rig();
        r.Source.Presence = presence;
        await r.HarborAsync(true);
        await r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEmpty();
    }

    [Test]
    public async Task HarborOn_PluginNotInUse_LeavesItAlone()
    {
        // The helm switched "Use the server's Collision Alerts plugin" off:
        // this plotter does not touch what other apps aboard show.
        var r = new Rig();
        r.Source.Enabled = false;
        await r.HarborAsync(true);
        await Assert.That(r.Api.Calls).IsEmpty();
    }

    [Test]
    public async Task HarborOn_PutRefused_ToastsAndDoesNotResumeLater()
    {
        var r = new Rig();
        r.Api.Result = ApiResult.Fail("Unauthorized", 401);
        await r.HarborAsync(true);

        await Assert.That(r.Toasts.Warnings.Single())
            .IsEqualTo("Couldn't pause the server's collision alarms (login with write permission). They stay on.");

        await r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
    }

    [Test]
    public async Task HarborOn_ServerError_DoesNotBlameTheLogin()
    {
        var r = new Rig();
        r.Api.Result = ApiResult.Fail("broken", 500);
        await r.HarborAsync(true);
        await r.HarborAsync(false);
        await Assert.That(r.Toasts.Warnings.Single())
            .IsEqualTo("Couldn't pause the server's collision alarms (server error). They stay on.");
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
    }

    [Test]
    [Arguments(null)]
    [Arguments(504)]
    public async Task HarborOn_NoAnswer_IsUndoneByHarborOff(int? status)
    {
        // The pause may have reached the server: say so, and undo it.
        var r = new Rig();
        r.Api.Result = ApiResult.Fail("timed out", status);
        await r.HarborAsync(true);
        await Assert.That(r.Toasts.Warnings.Single())
            .IsEqualTo("No answer to pausing the server's collision alarms. They may be paused until Harbour mode is switched off.");

        r.Api.Result = ApiResult.Ok;
        await r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task HarborOn_PutThrows_ToastsInsteadOfThrowing()
    {
        // Never into Blazor's error UI.
        var r = new Rig();
        r.Api.Throws = new InvalidOperationException("boom");
        await r.HarborAsync(true);
        await Assert.That(r.Toasts.Warnings).IsEquivalentTo(new[] { CollisionAlertsPauseService.PauseUnansweredMessage });
    }

    // --- Harbour off ---------------------------------------------------

    [Test]
    [Arguments(null, 1)]
    // The pause has not come back over the socket yet (slow self tier), so the
    // flag is unknown or still says running. The pause went out: undo it.
    [Arguments(null, null)]
    [Arguments(0, null)]
    public async Task HarborOff_ResumesTheOwnPause(int? pausedBefore, int? echoed)
    {
        var r = new Rig();
        if (pausedBefore is { } before) r.Paused(before);
        await r.HarborAsync(true);
        if (echoed is { } after) r.Paused(after);
        await r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task HarborOff_ResumeRefused_Toasts()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        r.Paused(1);
        r.Api.Result = ApiResult.Fail(null, 403);
        await r.HarborAsync(false);
        await Assert.That(r.Toasts.Warnings).IsEquivalentTo(new[] { CollisionAlertsPauseService.ResumeDeniedMessage });
    }

    [Test]
    public async Task HarborOff_PauseAlreadyExpired_NoPut()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        r.Paused(1);
        r.Paused(0);                       // the plugin's pause ran out
        await r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
    }

    [Test]
    public async Task PauseFoundOnStartup_HarborOff_NeverAutoResumes()
    {
        // Harbour mode resets on reload while the server stays paused, or
        // another app (KIP) paused it: visible, never undone silently.
        var r = new Rig();
        r.Client.Data.Apply("navigation.collisionAlerts.paused", 1.0);
        await Assert.That(r.Service.Paused).IsTrue();

        await r.HarborAsync(false);
        r.Source.Presence = CollisionAlertsPresence.Quiet;
        await r.HarborAsync(true);
        await r.HarborAsync(false);

        await Assert.That(r.Api.Calls).IsEmpty();
        await Assert.That(r.Service.Paused).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task QuickOnOff_WhilePauseInFlight_ResumesAfterIt(bool answered)
    {
        // Harbour on and straight off again before the server answered:
        // the resume goes out after the pause, never before or not at all.
        var r = new Rig();
        var hold = new TaskCompletionSource<ApiResult>();
        r.Api.Hold = hold;
        var on = r.HarborAsync(true);
        var off = r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });

        hold.SetResult(answered ? ApiResult.Ok : ApiResult.Fail("timed out"));
        await on;
        await off;

        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(r.Toasts.Shown).IsEmpty();
    }

    // --- plugin turns active while Harbour mode is on -----------------

    [Test]
    public async Task PluginTurnsActiveDuringHarbor_PausesOnce()
    {
        // No traffic in range when Harbour mode started (plugin idle); the
        // first boat it reports makes it active: pause then.
        var r = new Rig();
        r.Source.Presence = CollisionAlertsPresence.Stale;
        await r.HarborAsync(true);
        await Assert.That(r.Api.Calls).IsEmpty();

        r.Source.Presence = CollisionAlertsPresence.Active;
        r.Client.RaiseDataChanged();
        r.Client.RaiseDataChanged();
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });

        r.Paused(1);
        await r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PluginTurnsActiveDuringHarbor_FailedPause_NoRetry()
    {
        var r = new Rig();
        r.Source.Presence = CollisionAlertsPresence.Stale;
        r.Api.Result = ApiResult.Fail(null, 401);
        await r.HarborAsync(true);

        r.Source.Presence = CollisionAlertsPresence.Active;
        r.Client.RaiseDataChanged();
        r.Client.RaiseDataChanged();

        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
        await Assert.That(r.Toasts.Warnings).IsEquivalentTo(new[] { CollisionAlertsPauseService.PauseDeniedMessage });
    }

    [Test]
    public async Task PluginActive_HarborOff_NeverPausesFromData()
    {
        var r = new Rig();
        _ = r.Service;
        r.Client.RaiseDataChanged();
        await Assert.That(r.Api.Calls).IsEmpty();
    }

    [Test]
    public async Task PauseRanOutDuringHarbor_IsNotRenewed()
    {
        // The helm is told the alarms are back; renewing the pause behind
        // their back would contradict that.
        var r = new Rig();
        await r.HarborAsync(true);
        r.Paused(1);
        r.Paused(0);
        r.Client.RaiseDataChanged();
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
    }

    [Test]
    public async Task NextHarborSession_PausesAgain()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        r.Paused(1);
        await r.HarborAsync(false);
        r.Paused(0);
        await r.HarborAsync(true);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false, true }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // --- Harbour mode rolled back by the page --------------------------

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task HarborRolledBack_ResumesOnce(bool dataEventFirst)
    {
        // The pause went out, then the chart update failed and the page
        // turned Harbour mode back off. Whichever comes first resumes, a
        // data event or the page's own call; the other sends nothing more.
        var r = new Rig();
        await r.HarborAsync(true);
        r.Settings.HarborMode = false;
        if (dataEventFirst) r.Client.RaiseDataChanged();
        await r.Service.HarborModeChangedAsync(false);
        r.Client.RaiseDataChanged();
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task HarborRolledBack_NextHarborSession_PausesAgain()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        r.Settings.HarborMode = false;
        r.Client.RaiseDataChanged();
        await r.HarborAsync(true);

        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false, true }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task HarborRolledBack_ResumeRefused_ToastsOnce()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        r.Api.Result = ApiResult.Fail(null, 403);
        r.Settings.HarborMode = false;
        r.Client.RaiseDataChanged();
        r.Client.RaiseDataChanged();
        await r.Service.HarborModeChangedAsync(false);

        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(r.Toasts.Warnings).IsEquivalentTo(new[] { CollisionAlertsPauseService.ResumeDeniedMessage });
    }

    [Test]
    public async Task OutsidePauseRunsOut_DuringHarbor_RepausesWithoutResumedToast()
    {
        // Another app paused the plugin, Harbour mode came on meanwhile
        // (nothing to pause). When that pause runs out, Harbour mode pauses
        // the plugin itself: "alarms resumed" would be wrong.
        var r = new Rig();
        r.Paused(1);
        r.Source.Presence = CollisionAlertsPresence.Quiet;
        await r.HarborAsync(true);
        await Assert.That(r.Api.Calls).IsEmpty();

        r.Source.Presence = CollisionAlertsPresence.Active;
        r.Paused(0);

        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
        await Assert.That(r.Toasts.Shown).IsEmpty();
    }

    // --- pause flips --------------------------------------------------

    [Test]
    public async Task PauseExpires_WhileHarborOn_TellsTheHelm()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        r.Paused(1);
        r.Paused(0);
        await Assert.That(r.Toasts.Shown.Single(t => t.Level == ToastLevel.Info).Message)
            .IsEqualTo("Server collision alarms resumed; Harbour mode still hides moored targets.");
    }

    [Test]
    public async Task PauseExpires_WhileTheLinkIsAway_TellsTheHelm()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        r.Paused(1);
        r.Reconnect();
        await Assert.That(r.Service.Paused).IsFalse();
        await Assert.That(r.Toasts.Shown).IsEmpty();

        r.Paused(0);
        await Assert.That(r.Toasts.Shown.Single().Message).IsEqualTo(CollisionAlertsPauseService.ResumedWhileHarborMessage);
        // Nothing left to resume.
        await r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
    }

    [Test]
    public async Task PauseStands_AfterTheLinkWasAway_IsStillHarborModes()
    {
        var r = new Rig();
        await r.HarborAsync(true);
        r.Paused(1);
        r.Reconnect();
        r.Paused(1);
        await Assert.That(r.Service.Paused).IsTrue();
        await Assert.That(r.Toasts.Shown).IsEmpty();

        await r.HarborAsync(false);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PauseEnds_HarborOff_NoToast()
    {
        var r = new Rig();
        r.Paused(1);
        _ = r.Service;
        r.Paused(0);
        await Assert.That(r.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task FirstPublish_Zero_IsNotAResume()
    {
        // null -> 0 (plugin starts, or the REST seed lands) is not a resume.
        var r = new Rig();
        r.Settings.HarborMode = true;
        _ = r.Service;
        r.Paused(0);
        await Assert.That(r.Toasts.Shown).IsEmpty();
    }

    // --- quiet chip ---------------------------------------------------

    [Test]
    public async Task ShownQuiet_FollowsTheSource_WhileInUseAndConnected()
    {
        var r = new Rig();
        r.Source.Quiet = CollisionAlertsQuiet.Region;
        await Assert.That(r.Service.ShownQuiet).IsEqualTo(CollisionAlertsQuiet.Region);

        r.Source.Enabled = false;
        await Assert.That(r.Service.ShownQuiet).IsEqualTo(CollisionAlertsQuiet.None);

        r.Source.Enabled = true;
        r.Client.Disconnect();
        await Assert.That(r.Service.ShownQuiet).IsEqualTo(CollisionAlertsQuiet.None);
    }

    [Test]
    public async Task Changed_FiresWhenTheShownReasonChanges()
    {
        var r = new Rig();
        _ = r.Service;
        r.Source.Quiet = CollisionAlertsQuiet.Moored;
        r.Client.RaiseDataChanged();
        await Assert.That(r.ChangedCount).IsEqualTo(1);

        r.Client.Disconnect();                    // hides the chip
        await Assert.That(r.ChangedCount).IsEqualTo(2);

        r.Source.Enabled = false;                 // switched off in Settings
        r.Client.Connect();                       // still hidden: no change
        r.Settings.InvokeOnSettingsChanged();
        await Assert.That(r.ChangedCount).IsEqualTo(2);

        r.Source.Enabled = true;
        r.Settings.InvokeOnSettingsChanged();     // shows again
        await Assert.That(r.ChangedCount).IsEqualTo(3);
    }

    [Test]
    public async Task ShownQuietIsStale_FollowsTheSource_OnlyWhileShown()
    {
        var r = new Rig();
        r.Source.Quiet = CollisionAlertsQuiet.Region;
        r.Source.QuietIsStale = true;
        await Assert.That(r.Service.ShownQuietIsStale).IsTrue();

        r.Source.Quiet = CollisionAlertsQuiet.None;
        await Assert.That(r.Service.ShownQuietIsStale).IsFalse();
    }

    [Test]
    public async Task Changed_FiresWhenTheReasonGoesStale()
    {
        var r = new Rig();
        r.Source.Quiet = CollisionAlertsQuiet.Moored;
        _ = r.Service;
        r.Source.QuietIsStale = true;
        r.Client.RaiseDataChanged();
        await Assert.That(r.ChangedCount).IsEqualTo(1);
    }

    [Test]
    public async Task Resume_Puts0()
    {
        var r = new Rig();
        await Assert.That(await r.Service.ResumeAsync()).IsTrue();
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { false });
        await Assert.That(r.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Resume_Refused_Toasts()
    {
        var r = new Rig();
        r.Api.Result = ApiResult.Fail("Forbidden", 403);
        await Assert.That(await r.Service.ResumeAsync()).IsFalse();
        await Assert.That(r.Toasts.Warnings).IsEquivalentTo(new[] { CollisionAlertsPauseService.ResumeDeniedMessage });
    }

    [Test]
    public async Task Resume_NoAnswer_SaysSo()
    {
        var r = new Rig();
        r.Api.Throws = new HttpRequestException("offline");
        await Assert.That(await r.Service.ResumeAsync()).IsFalse();
        await Assert.That(r.Toasts.Warnings).IsEquivalentTo(new[] { CollisionAlertsPauseService.ResumeFailedMessage });
    }

    [Test]
    public async Task HarborOn_ViaSettingsEvent_PausesOnlyOnce()
    {
        // In the app, turning Harbour mode on raises OnSettingsChanged
        // (Observe) before the page calls HarborModeChangedAsync.
        var r = new Rig();
        _ = r.Service;
        r.Settings.HarborMode = true;
        r.Settings.InvokeOnSettingsChanged();
        await r.Service.HarborModeChangedAsync(true);
        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true });
    }

    [Test]
    public async Task HarborOn_ViaSettingsEvent_ThenRolledBack_ResumesOnce()
    {
        // Harbour mode on raises OnSettingsChanged and the pause goes out at
        // once; the chart update then fails and the page turns Harbour mode
        // back off (another settings event) and reports it. One resume.
        var r = new Rig();
        _ = r.Service;
        r.Settings.HarborMode = true;
        r.Settings.InvokeOnSettingsChanged();
        r.Settings.HarborMode = false;
        r.Settings.InvokeOnSettingsChanged();
        await r.Service.HarborModeChangedAsync(false);

        await Assert.That(r.Api.Calls).IsEquivalentTo(new[] { true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Changed_FiresOnPauseFlipsOnly()
    {
        var r = new Rig();
        _ = r.Service;
        r.Client.RaiseDataChanged();        // unrelated data
        await Assert.That(r.ChangedCount).IsEqualTo(0);
        r.Paused(1);
        r.Paused(1);
        await Assert.That(r.ChangedCount).IsEqualTo(1);
        r.Paused(0);
        await Assert.That(r.ChangedCount).IsEqualTo(2);
        await Assert.That(r.Service.Paused).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AChangeThatIsNoLongerSo_SendsNothing(bool on)
    {
        // Switched back before the change got its turn: the setting counts.
        var r = new Rig();
        await r.HarborAsync(!on);
        var sent = r.Api.Calls.ToList();

        await r.Service.HarborModeChangedAsync(on);

        await Assert.That(r.Api.Calls).IsEquivalentTo(sent);
    }

    [Test]
    public async Task WithNobodyWatching_TheHelmIsStillTold()
    {
        var r = new Rig();
        var service = new CollisionAlertsPauseService(r.Source, r.Api, r.Client, r.Settings, r.Toasts,
            NullLogger<CollisionAlertsPauseService>.Instance);
        r.Settings.HarborMode = true;
        await service.HarborModeChangedAsync(true);
        r.Paused(1);
        r.Paused(0);
        await Assert.That(r.Toasts.Shown.Count(t => t.Level == ToastLevel.Info)).IsEqualTo(1);
    }
}
