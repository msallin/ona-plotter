using Bunit;
using Microsoft.AspNetCore.Components;
using OnaPlotter.Components.Layout;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the topbar update chip: under a service worker it
/// shows only once the next build is installed and waiting ("Update
/// ready"), because a reload alone reloads the installed build; without a
/// worker the host's new build is enough ("Update available"). A tap is
/// the only thing that applies it.
/// </summary>
public class UpdateChipTests
{
    private static (IRenderedComponent<UpdateChip> cut, Func<int> taps) Render(BunitContext ctx,
        bool workerReady, bool hostUpdate, bool hasWorker)
    {
        int taps = 0;
        var cut = ctx.Render<UpdateChip>(p => p
            .Add(x => x.WorkerUpdateReady, workerReady)
            .Add(x => x.HostUpdateAvailable, hostUpdate)
            .Add(x => x.HasServiceWorker, hasWorker)
            .Add(x => x.OnApply, EventCallback.Factory.Create(new object(), () => taps++)));
        return (cut, () => taps);
    }

    [Test]
    public async Task Waiting_Build_Shows_Update_Ready_And_A_Tap_Applies_It()
    {
        using var ctx = new BunitContext();
        var (cut, taps) = Render(ctx, workerReady: true, hostUpdate: true, hasWorker: true);

        var chip = cut.Find("button.update-available-chip");
        await Assert.That(chip.TextContent).Contains("Update ready");
        await Assert.That(chip.GetAttribute("aria-label")).IsEqualTo("Update ready - reload");
        await chip.ClickAsync(new());
        await Assert.That(taps()).IsEqualTo(1);
    }

    [Test]
    public async Task Host_Update_Under_A_Worker_Waits_For_The_Build_To_Install()
    {
        // A reload now would load the installed build again: no chip
        // until the new build's worker is waiting.
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx, workerReady: false, hostUpdate: true, hasWorker: true);
        await Assert.That(cut.Markup.Trim()).IsEmpty();
    }

    [Test]
    public async Task Host_Update_Without_A_Worker_Shows_Update_Available()
    {
        using var ctx = new BunitContext();
        var (cut, taps) = Render(ctx, workerReady: false, hostUpdate: true, hasWorker: false);

        var chip = cut.Find("button.update-available-chip");
        await Assert.That(chip.TextContent).Contains("Update available");
        await chip.ClickAsync(new());
        await Assert.That(taps()).IsEqualTo(1);
    }

    [Test]
    public async Task Nothing_New_Shows_Nothing()
    {
        using var ctx = new BunitContext();
        await Assert.That(Render(ctx, false, false, true).cut.Markup.Trim()).IsEmpty();
        await Assert.That(Render(ctx, false, false, false).cut.Markup.Trim()).IsEmpty();
    }

    [Test]
    [Arguments(true, true, true, true)]
    [Arguments(true, false, false, true)]
    [Arguments(false, true, true, false)]
    [Arguments(false, true, false, true)]
    [Arguments(false, false, false, false)]
    [Arguments(false, false, true, false)]
    public async Task IsVisible_Matches_The_Rendered_Rule(bool workerReady, bool hostUpdate, bool hasWorker, bool expected)
    {
        // The layout counts the chip among its status chips with this rule.
        await Assert.That(UpdateChip.IsVisible(workerReady, hostUpdate, hasWorker)).IsEqualTo(expected);
    }
}
