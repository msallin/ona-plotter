using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Reload of <see cref="ChartUnavailable"/>: it asks whether the server
/// answers first, as a reload without one ends on the browser's error page.
/// </summary>
public class ChartUnavailableTests
{
    private const string ServerSilent = "The server does not answer";

    private sealed class Rig : IAsyncDisposable
    {
        private readonly BunitContext _ctx = new();
        private readonly JSRuntimeInvocationHandler<bool> _probe;

        public Rig()
        {
            _probe = _ctx.JSInterop.Setup<bool>("onaReloadWouldFail");
            Cut = _ctx.Render<ChartUnavailable>(p => p.Add(c => c.Failure, MapEngineFailure.Stopped).Add(c => c.Closable, true));
        }

        public IRenderedComponent<ChartUnavailable> Cut { get; }
        public int Reloads => _ctx.Services.GetRequiredService<BunitNavigationManager>().History.Count(h => h.Options.ForceLoad);
        public int Probes => _probe.Invocations.Count;
        public bool ReloadDisabled => Button("Reload").HasAttribute("disabled");

        public AngleSharp.Dom.IElement Button(string text) => Cut.FindAll("button").Single(b => b.TextContent.Trim() == text);

        public void Answer(bool wouldFail) => _probe.SetResult(wouldFail);
        public void Break(Exception ex) => _probe.SetException(ex);
        public Task LeaveAsync() => _ctx.DisposeComponentsAsync();
        public ValueTask DisposeAsync() => _ctx.DisposeAsync();
    }

    [Test]
    public async Task A_Server_That_Answers_Lets_The_Page_Reload_Once()
    {
        await using var rig = new Rig();
        var tap = rig.Button("Reload").ClickAsync(new());
        await Assert.That((rig.Reloads, rig.ReloadDisabled)).IsEqualTo((0, true));

        rig.Answer(wouldFail: false);
        await tap;

        await Assert.That(rig.Reloads).IsEqualTo(1);
        await Assert.That(rig.Cut.Markup).DoesNotContain(ServerSilent);
    }

    [Test]
    public async Task A_Server_That_Does_Not_Answer_Keeps_The_Page_Until_The_Next_Try()
    {
        await using var rig = new Rig();
        var tap = rig.Button("Reload").ClickAsync(new());
        rig.Answer(wouldFail: true);
        await tap;

        await Assert.That(rig.Cut.Markup).Contains(ServerSilent);
        await Assert.That((rig.Reloads, rig.ReloadDisabled)).IsEqualTo((0, false));

        rig.Answer(wouldFail: false);
        await rig.Button("Reload").ClickAsync(new());
        await Assert.That(rig.Reloads).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Notice_That_Went_During_The_Check_Does_Not_Reload(bool closed)
    {
        await using var rig = new Rig();
        var tap = rig.Button("Reload").ClickAsync(new());

        if (closed) await rig.Button("Close").ClickAsync(new());
        // The chart draws again: the page takes the notice away.
        else await rig.LeaveAsync();
        rig.Answer(wouldFail: false);
        await tap;

        await Assert.That(rig.Reloads).IsEqualTo(0);
    }

    [Test]
    public async Task A_Second_Tap_During_The_Check_Asks_The_Server_Once()
    {
        await using var rig = new Rig();
        var tap = rig.Button("Reload").ClickAsync(new());
        // bUnit delivers it though the button is disabled.
        await rig.Button("Reload").ClickAsync(new());

        await Assert.That(rig.Probes).IsEqualTo(1);
        rig.Answer(wouldFail: false);
        await tap;
    }

    [Test]
    public async Task A_Page_That_Is_Going_Is_Not_Reloaded()
    {
        await using var rig = new Rig();
        var tap = rig.Button("Reload").ClickAsync(new());
        rig.Break(new JSDisconnectedException("gone"));
        await tap;

        await Assert.That((rig.Reloads, rig.ReloadDisabled)).IsEqualTo((0, false));
    }

    [Test]
    public async Task A_Check_That_Breaks_Does_Not_Hold_The_Reload_Back()
    {
        await using var rig = new Rig();
        var tap = rig.Button("Reload").ClickAsync(new());
        rig.Break(new JSException("not a function"));
        await tap;

        await Assert.That(rig.Reloads).IsEqualTo(1);
    }
}
