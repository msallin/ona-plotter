using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>Pins <see cref="EngineFallbackHold"/>: the reload waits for the
/// page, the helm is told meanwhile, and it is handed out once.</summary>
public class EngineFallbackHoldTests
{
    [Test]
    public async Task Without_An_Edit_The_Reload_Is_Handed_Out_At_Once_And_Once()
    {
        var toasts = new ToastService();
        var hold = new EngineFallbackHold(() => false, toasts);
        Action reload = () => { };
        await Assert.That(hold.Release() is null).IsTrue();

        hold.Set(reload);

        await Assert.That(toasts.Active).IsEmpty();
        await Assert.That(hold.Release() == reload).IsTrue();
        await Assert.That(hold.Release() is null).IsTrue();
    }

    [Test]
    public async Task An_Edit_Holds_The_Reload_And_The_Helm_Is_Told_Until_It_Ends()
    {
        bool held = true;
        var toasts = new ToastService();
        var hold = new EngineFallbackHold(() => held, toasts);

        hold.Set(() => { });
        await Assert.That(hold.Release() is null).IsTrue();
        var toast = toasts.Active.Single();
        await Assert.That(toast.Message).IsEqualTo(EngineFallbackHold.HeldMessage);
        await Assert.That(toast.Level).IsEqualTo(ToastLevel.Error);

        held = false;
        await Assert.That(hold.Release() is null).IsFalse();
        await Assert.That(toasts.Active).IsEmpty();
    }

    [Test]
    public async Task The_Reload_Leaves_Time_To_Read_The_News_The_Page_Waited_For()
    {
        bool? awaitsNews = true;
        var time = new FakeTimeProvider();
        var hold = new EngineFallbackHold(() => false, new ToastService(), () => awaitsNews, time);
        hold.Set(() => { });
        time.Advance(TimeSpan.FromSeconds(30));
        await Assert.That(hold.Release() is null).IsTrue();

        awaitsNews = false;
        await Assert.That(hold.Release() is null).IsTrue();
        time.Advance(EngineFallbackHold.ReadTime - TimeSpan.FromSeconds(1));
        await Assert.That(hold.Release() is null).IsTrue();
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(hold.Release() is null).IsFalse();
    }

    [Test]
    public async Task News_That_Cannot_Come_Any_More_Hold_Nothing()
    {
        bool? awaitsNews = true;
        var hold = new EngineFallbackHold(() => false, new ToastService(), () => awaitsNews, new FakeTimeProvider());
        hold.Set(() => { });
        await Assert.That(hold.Release() is null).IsTrue();

        awaitsNews = null;

        await Assert.That(hold.Release() is null).IsFalse();
    }

    [Test]
    public async Task A_Page_That_Left_Drops_The_Reload_And_The_Toast()
    {
        bool held = true;
        var toasts = new ToastService();
        var hold = new EngineFallbackHold(() => held, toasts);
        hold.Set(() => { });

        hold.Dispose();
        held = false;

        await Assert.That(toasts.Active).IsEmpty();
        await Assert.That(hold.Release() is null).IsTrue();
    }
}
