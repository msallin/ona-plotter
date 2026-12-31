using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Components.Shared;
using OnaPlotter.Services.State;

namespace OnaPlotter.Tests.Components;

/// <summary>An overlay's hold on the chart: for as long as the helm can see it,
/// whatever becomes of its script. A hold left behind would keep the chart from
/// following the boat.</summary>
public class HoldsChartTests
{
    private sealed class Overlay : BunitContext
    {
        public ChartHold Chart { get; } = new();
        public RecordingLogger<HoldsChart> Log { get; } = new();
        public int Closed { get; private set; }

        public Overlay()
        {
            JSInterop.Mode = JSRuntimeMode.Loose;
            Services.AddSingleton(Chart);
            Services.AddSingleton<ILogger<HoldsChart>>(Log);
        }

        public IRenderedComponent<HoldsChart> Open() => Render<HoldsChart>(p => p.Add(h => h.OnHidden, () => Closed++));

        /// <summary>Opens it with a script that loads when the test says.</summary>
        public IRenderedComponent<HoldsChart> OpenWith(HeldImport script)
        {
            Services.AddSingleton(script.Around(JSInterop.JSRuntime));
            return Open();
        }
    }

    [Test]
    public async Task It_Holds_While_It_Is_Shown_And_Lets_The_Overlay_Close_When_Hidden()
    {
        await using var page = new Overlay();
        var cut = page.Open();
        await Assert.That(page.Chart.IsHeld).IsTrue();
        // The script watches this element, which the style sheet keeps unseen.
        await Assert.That(cut.Find("span.holds-chart").GetAttribute("aria-hidden")).IsEqualTo("true");
        var watched = (ElementReference)page.JSInterop.Invocations["watchShown"].Single().Arguments[0]!;
        await Assert.That(watched.Id).IsNotNull().And.IsNotEmpty();

        await cut.InvokeAsync(() => cut.Instance.OnShown(false));
        await Assert.That((page.Chart.IsHeld, page.Closed)).IsEqualTo((false, 1));

        // One that stays open holds again once it is back.
        await cut.InvokeAsync(() => cut.Instance.OnShown(true));
        await Assert.That((page.Chart.IsHeld, page.Closed)).IsEqualTo((true, 1));
        // Drawn anew it is still the one watched.
        cut.Render();
        await Assert.That(page.JSInterop.Invocations["watchShown"].Count).IsEqualTo(1);
    }

    [Test]
    public async Task One_That_Has_Closed_Holds_No_More_Whatever_The_Page_Says_Late()
    {
        await using var page = new Overlay();
        var cut = page.Open();
        var overlay = cut.Instance;

        await page.DisposeComponentsAsync();
        await Assert.That(page.Chart.IsHeld).IsFalse();
        await page.Renderer.Dispatcher.InvokeAsync(() => overlay.OnShown(true));

        await Assert.That(page.Chart.IsHeld).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task One_That_Closes_While_Its_Script_Loads_Is_Not_Watched_And_No_Fault(bool fails)
    {
        await using var page = new Overlay();
        var script = new HeldImport(HoldsChart.ModulePath);
        page.OpenWith(script);
        await Assert.That(page.Chart.IsHeld).IsTrue();

        await page.DisposeComponentsAsync();
        await page.Renderer.Dispatcher.InvokeAsync(() =>
        {
            if (fails) script.Arrive.SetException(new JSException("offline"));
            else script.Arrive.SetResult();
        });

        await Assert.That(page.Chart.IsHeld).IsFalse();
        await Assert.That(page.JSInterop.Invocations["watchShown"]).IsEmpty();
        await Assert.That(page.Log.Entries).IsEmpty();
        await Assert.That(page.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    public static IEnumerable<Func<(Exception Fault, int Errors)>> Faults() =>
    [
        () => (new JSException("offline"), 1),
        () => (new JSDisconnectedException("gone"), 0),
    ];

    [Test]
    [MethodDataSource(nameof(Faults))]
    public async Task Without_Its_Script_It_Holds_Until_It_Closes(Exception fault, int errors)
    {
        await using var page = new Overlay();
        var script = new HeldImport(HoldsChart.ModulePath);
        script.Arrive.SetException(fault);

        page.OpenWith(script);
        await Assert.That(page.Chart.IsHeld).IsTrue();
        await Assert.That(page.Log.Entries.Count(e => e.Level == LogLevel.Error)).IsEqualTo(errors);

        await page.DisposeComponentsAsync();
        await Assert.That(page.Chart.IsHeld).IsFalse();
    }
}
