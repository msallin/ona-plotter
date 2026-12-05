using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// The one-time toast after the move to CPA sailing areas
/// (<see cref="CpaModelNotice"/>), shown by the main layout once the
/// settings load.
/// </summary>
public class CpaModelNoticeTests
{
    [Test]
    public async Task Pending_ShowsWarningWithReview_AndAcknowledges()
    {
        var settings = new FakeSettings { CpaModelNoticePending = true };
        var toasts = new ToastService();
        bool opened = false;

        bool shown = CpaModelNotice.ShowIfPending(settings, toasts, () => opened = true);

        await Assert.That(shown).IsTrue();
        var t = toasts.Active.Single();
        await Assert.That(t.Message).IsEqualTo(
            "CPA alarm now judges crossing ahead and uses your custom limits; review Settings > Alarms");
        await Assert.That(t.Level).IsEqualTo(ToastLevel.Warning);
        await Assert.That(t.ActionLabel).IsEqualTo("Review");
        await Assert.That(settings.CpaModelNoticePending).IsFalse()
            .Because("shown once, never again");

        await t.Action!();
        await Assert.That(opened).IsTrue();
    }

    [Test]
    public async Task NotPending_ShowsNothing()
    {
        var toasts = new ToastService();
        await Assert.That(CpaModelNotice.ShowIfPending(new FakeSettings(), toasts, () => { })).IsFalse();
        await Assert.That(toasts.Active.Count).IsEqualTo(0);
    }
}
