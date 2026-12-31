using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the toast service's added contracts: dedup of repeated
/// (message, level) pairs, pinned non-auto-dismiss flow, and the
/// LogException helper that keeps raw exception strings out of the
/// helm-facing UI. The pre-existing Show / Success / etc. behaviour
/// is exercised indirectly through these tests; if a regression
/// drops them the dedup test fails first.
/// </summary>
public class ToastServiceTests
{
    [Test]
    public async Task Show_DedupesIdenticalActiveToasts_RefreshesExpiry()
    {
        // A flaky transport firing the same "Failed to fetch" 5 times
        // in 200 ms must not pile up. Same (message, level) -> the
        // existing toast's expiry is bumped, no second card appears.
        var clock = TestClock.New();
        var svc = new ToastService(clock);

        svc.Show("Failed to fetch", ToastLevel.Error, durationSec: 6);
        var firstId = svc.Active[0].Id;
        var firstExpiry = svc.Active[0].ExpiresAt;
        clock.Advance(TimeSpan.FromMilliseconds(100));
        svc.Show("Failed to fetch", ToastLevel.Error, durationSec: 6);

        await Assert.That(svc.Active.Count).IsEqualTo(1);
        // Same toast (same Id), refreshed expiry. Asserting on Id keeps
        // the test honest about the refresh-vs-replace contract.
        await Assert.That(svc.Active[0].Id).IsEqualTo(firstId);
        await Assert.That(svc.Active[0].ExpiresAt).IsGreaterThan(firstExpiry);
    }

    [Test]
    public async Task Show_RefreshedToast_LeavesTheScreenAtItsNewExpiry()
    {
        // The screen draws what is active when a change is announced, and
        // only then: a toast nobody announces as gone stays there.
        var clock = TestClock.New();
        var svc = new ToastService(clock);
        int onScreen = 0;
        svc.OnChanged += () => onScreen = svc.Active.Count;

        svc.Show("Repeating", ToastLevel.Error, durationSec: 1);
        clock.Advance(TimeSpan.FromMilliseconds(600));
        svc.Show("Repeating", ToastLevel.Error, durationSec: 1); // now until 1.6 s

        clock.Advance(TimeSpan.FromMilliseconds(500));
        await Assert.That(onScreen).IsEqualTo(1)
            .Because("the first showing's expiry (1 s) no longer counts");

        clock.Advance(TimeSpan.FromMilliseconds(500));
        await Assert.That(onScreen).IsEqualTo(0);
    }

    [Test]
    public async Task Show_DifferentMessages_StackNormally()
    {
        // Dedup is keyed on (message, level); a different message
        // (or the same message at a different level) must coexist.
        var svc = new ToastService(TestClock.New());

        svc.Show("Save route failed");
        svc.Show("Saved");
        svc.Show("Save route failed", ToastLevel.Error);   // same text, different level

        await Assert.That(svc.Active.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Show_SkipsDedupForActionToasts()
    {
        // Action toasts (with an Undo / Next-WP button) are dedup-
        // ineligible because the action callback is bound to a
        // specific moment-in-time state; a refresh would silently
        // swap the helm's "Undo" target. Pinned by the
        // ActionLabel-is-null branch in the dedup test inside Show.
        var svc = new ToastService(TestClock.New());

        svc.ShowAction("Discarded edit", "Undo", () => Task.CompletedTask);
        svc.ShowAction("Discarded edit", "Undo", () => Task.CompletedTask);

        await Assert.That(svc.Active.Count).IsEqualTo(2);
        // Both toasts must retain their action character + carry
        // distinct Ids - a regression that broke ShowAction to
        // always strip the ActionLabel would still produce Count == 2
        // if the timing landed right; this assertion catches it.
        await Assert.That(svc.Active[0].ActionLabel).IsEqualTo("Undo");
        await Assert.That(svc.Active[1].ActionLabel).IsEqualTo("Undo");
        await Assert.That(svc.Active[0].Id).IsNotEqualTo(svc.Active[1].Id);
    }

    [Test]
    public async Task Pinned_DoesNotAutoDismiss()
    {
        // The MOB read-back use case: helm reads lat/lon aloud over
        // VHF; a 30 s timer dropping the card mid-sentence is the
        // bug we're fixing. Pinned toasts must still be active
        // an hour after creation.
        var clock = TestClock.New();
        var svc = new ToastService(clock);

        var id = svc.Pinned("MOB! 47.123 N 8.456 E", ToastLevel.Error);
        clock.Advance(TimeSpan.FromHours(1));

        await Assert.That(svc.Active.Count).IsEqualTo(1);
        await Assert.That(svc.Active[0].Id).IsEqualTo(id);
        await Assert.That(svc.Active[0].IsPinned).IsTrue();
    }

    [Test]
    public async Task Pinned_DismissedExplicitly_Removes()
    {
        // The caller's responsibility: when the underlying state
        // clears (helm tapped MOB-recovered), explicitly Dismiss
        // the pinned toast.
        var svc = new ToastService(TestClock.New());

        var id = svc.Pinned("Pinned card", ToastLevel.Info);
        await Assert.That(svc.Active.Count).IsEqualTo(1);

        svc.Dismiss(id);

        await Assert.That(svc.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task LogException_ShowsGenericToast_DoesNotLeakExceptionMessage()
    {
        // The contract: ex.Message must never reach the helm-facing
        // toast text. Devs see the trace in the browser console;
        // helms see "{action} failed - check the browser console".
        var svc = new ToastService(TestClock.New());
        var ex = new InvalidOperationException("internal-server-only details");

        svc.LogException(ex, "Save route");

        await Assert.That(svc.Active.Count).IsEqualTo(1);
        var toast = svc.Active[0];
        await Assert.That(toast.Level).IsEqualTo(ToastLevel.Error);
        await Assert.That(toast.Message).Contains("Save route");
        await Assert.That(toast.Message)
            .DoesNotContain("internal-server-only details")
            .Because("ex.Message must NEVER leak into the helm-facing toast");
        // No "check browser console" tail in the toast text: it is
        // useless for tablet helms (no DevTools) and unnecessary for
        // desktop devs (the relay POSTs the trace to the SK server
        // log via errorRelayBoot.js).
        await Assert.That(toast.Message)
            .DoesNotContain("browser console")
            .Because("dev-channel logging is via the handled-error log + the SK relay; toast stays helm-facing only");
    }

    [Test]
    public async Task LogException_LogsAHandledError_WithSanitisedAction()
    {
        // Error level reaches console.error and the SK server relay;
        // Critical (or Console.Error) would also raise Blazor's error
        // bar over a page that handled the failure. A waypoint name
        // with an embedded newline must not split the log entry.
        var logger = new RecordingLogger<ToastService>();
        var svc = new ToastService(TestClock.New(), logger);

        svc.LogException(new InvalidOperationException("oops"), "Save waypoint 'A\n\u0001B\tC'");

        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(logger.Entries[0].Message).IsEqualTo("OnaPlotter: Save waypoint 'A  B\tC' failed");
    }

    [Test]
    public async Task LogException_DedupesAcrossRepeatedCalls()
    {
        // Same action firing repeatedly (e.g. a polling fetch that
        // keeps failing) must dedup like ordinary Show. The toast
        // text is generated identically by the helper so the
        // (message, level) tuple is stable.
        var svc = new ToastService(TestClock.New());
        var ex = new InvalidOperationException("oops");

        svc.LogException(ex, "Fetch chart list");
        svc.LogException(ex, "Fetch chart list");
        svc.LogException(ex, "Fetch chart list");

        await Assert.That(svc.Active.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Pinned_NotDeduped_AllowsMultiplePinnedCards()
    {
        // Pinned toasts skip the dedup path. A simultaneous MOB +
        // anchor-drag scenario needs both pinned cards visible.
        var svc = new ToastService(TestClock.New());

        svc.Pinned("Same text", ToastLevel.Error);
        svc.Pinned("Same text", ToastLevel.Error);

        await Assert.That(svc.Active.Count).IsEqualTo(2);
    }

    // Use case: alarm sound failed to wire up at boot. The helm must not
    // lose the "unavailable - Retry" card to a timer.
    [Test]
    public async Task PinnedAction_OutlivesAnyDuration_AndCarriesTheAction()
    {
        var now = TestClock.FixedUtcNow;
        var svc = new ToastService(new DelegateTimeProvider(() => now));
        int retries = 0;

        var id = svc.PinnedAction("Alarm sound unavailable", "Retry",
            () => { retries++; return Task.CompletedTask; }, ToastLevel.Error);
        now = now.AddDays(1);

        await Assert.That(svc.Active.Count).IsEqualTo(1);
        var t = svc.Active[0];
        await Assert.That(t.Id).IsEqualTo(id);
        await Assert.That(t.IsPinned).IsTrue();
        await Assert.That(t.Level).IsEqualTo(ToastLevel.Error);
        await Assert.That(t.ActionLabel).IsEqualTo("Retry");
        await t.Action!();
        await Assert.That(retries).IsEqualTo(1);
    }

    [Test]
    public async Task Every_Card_Is_Announced_As_It_Comes_And_Goes()
    {
        var clock = TestClock.New();
        var svc = new ToastService(clock);
        var onScreen = new List<int>();
        svc.OnChanged += () => onScreen.Add(svc.Active.Count);

        svc.Info("Saved");
        svc.ShowAction("Route deleted", "Undo", () => Task.CompletedTask, durationSec: 6);
        svc.Pinned("MOB! 47.123 N 8.456 E");
        svc.PinnedAction("Alarm sound unavailable", "Retry", () => Task.CompletedTask);
        await Assert.That(string.Join(' ', onScreen)).IsEqualTo("1 2 3 4");

        clock.Advance(TimeSpan.FromSeconds(4));
        clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.That(string.Join(' ', onScreen)).IsEqualTo("1 2 3 4 3 2");
    }

    [Test]
    public async Task A_Card_Tapped_Away_Takes_No_Later_One_With_It_When_Its_Time_Is_Up()
    {
        var clock = TestClock.New();
        var svc = new ToastService(clock);
        svc.Show("Saved", durationSec: 1);
        svc.Dismiss(svc.Active[0].Id);
        svc.Show("Saved", durationSec: 3);

        clock.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(svc.Active.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Card_Is_Gone_At_The_Instant_It_Expires()
    {
        var now = TestClock.FixedUtcNow;
        var svc = new ToastService(new DelegateTimeProvider(() => now));
        svc.Show("Saved", durationSec: 4);

        now = now.AddSeconds(4);

        await Assert.That(svc.Active).IsEmpty();
    }

    [Test]
    public async Task A_Repeated_Message_Is_Announced_Again()
    {
        var svc = new ToastService(TestClock.New());
        int announced = 0;
        svc.OnChanged += () => announced++;

        svc.Show("Saved");
        svc.Show("Saved");

        await Assert.That(announced).IsEqualTo(2);
    }
}
