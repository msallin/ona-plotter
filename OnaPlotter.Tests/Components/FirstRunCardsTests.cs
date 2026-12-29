using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OnaPlotter.Components.Map;
using OnaPlotter.Services;
using OnaPlotter.Services.State;

namespace OnaPlotter.Tests.Components;

/// <summary>The welcome card and the touch tip of a first visit: when each
/// shows, when it goes, and what is kept of that.</summary>
public class FirstRunCardsTests
{
    private const string Welcome = "hints.welcome.v1.dismissed";
    private const string Tip = "hints.mapLongPress.v1.dismissed";
    private static readonly TimeSpan TipStays = TimeSpan.FromSeconds(6);

    private readonly TimerAwareFakeTimeProvider _time = new(TestClock.FixedUtcNow);

    private (BunitContext Ctx, IRenderedComponent<FirstRunCards> Cut) Render(IKeyValueStore storage, bool again = false)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(storage);
        ctx.Services.AddSingleton<TimeProvider>(_time);
        ctx.Services.AddSingleton<ChartHold>();
        return (ctx, ctx.Render<FirstRunCards>(p => p.Add(c => c.ShowWelcomeAgain, again)));
    }

    private static Task ShowTipAsync(IRenderedComponent<FirstRunCards> cut) => cut.InvokeAsync(cut.Instance.ShowTipAsync);

    private static InMemoryKv Read(params string[] keys)
    {
        var storage = new InMemoryKv();
        foreach (var key in keys) storage.Values[key] = "1";
        return storage;
    }

    [Test]
    public async Task A_First_Visit_Shows_The_Welcome_Card_And_The_Tip_Only_After_It()
    {
        var storage = Read();
        var (ctx, cut) = Render(storage);
        await using var _ = ctx;
        await ShowTipAsync(cut);
        await Assert.That(cut.FindAll(".welcome-card")).Count().IsEqualTo(1);
        await Assert.That(cut.FindAll(".touch-coachmark")).IsEmpty();

        await cut.Find(".welcome-dismiss").ClickAsync(new());

        await Assert.That(cut.FindAll(".welcome-card")).IsEmpty();
        await Assert.That(cut.FindAll(".touch-coachmark")).Count().IsEqualTo(1);
        await Assert.That(storage.Values.Keys).IsEquivalentTo([Welcome]);
    }

    [Test]
    public async Task The_Tip_Goes_After_Six_Seconds_And_Is_Not_Shown_Again()
    {
        var storage = Read(Welcome);
        var (ctx, cut) = Render(storage);
        await using var _ = ctx;
        await ShowTipAsync(cut);

        _time.Advance(TipStays - TimeSpan.FromMilliseconds(1));
        await Assert.That(cut.FindAll(".touch-coachmark")).Count().IsEqualTo(1);
        _time.Advance(TimeSpan.FromMilliseconds(1));

        cut.WaitForState(() => cut.FindAll(".touch-coachmark").Count == 0);
        await Assert.That(storage.Values[Tip]).IsEqualTo("1");
    }

    [Test]
    public async Task A_Tap_Takes_The_Tip_Away()
    {
        var storage = new RecordingKv();
        storage.Values[Welcome] = "1";
        var (ctx, cut) = Render(storage);
        await using var _ = ctx;
        await ShowTipAsync(cut);

        await cut.Find(".touch-coachmark").ClickAsync(new());
        _time.Advance(TipStays);

        await Assert.That(cut.FindAll(".touch-coachmark")).IsEmpty();
        await Assert.That(storage.Writes).IsEquivalentTo([(Tip, "1")]);
    }

    [Test]
    public async Task A_Tap_Just_As_The_Time_Of_The_Tip_Is_Up_Stores_It_Once()
    {
        var storage = new RecordingKv();
        storage.Values[Welcome] = "1";
        var (ctx, cut) = Render(storage);
        await using var _ = ctx;
        await ShowTipAsync(cut);

        await cut.InvokeAsync(() =>
        {
            // From another thread, so the timer's callback waits for the tap.
            var timer = new Thread(() => _time.Advance(TipStays));
            timer.Start();
            timer.Join();
            return cut.Find(".touch-coachmark").ClickAsync(new());
        });
        await cut.InvokeAsync(() => { });

        await Assert.That(cut.FindAll(".touch-coachmark")).IsEmpty();
        await Assert.That(storage.Writes).IsEquivalentTo([(Tip, "1")]);
    }

    [Test]
    public async Task Cards_That_Were_Read_Stay_Away()
    {
        var (ctx, cut) = Render(Read(Welcome, Tip));
        await using var _ = ctx;

        await ShowTipAsync(cut);

        await Assert.That(cut.FindAll(".welcome-card, .touch-coachmark")).IsEmpty();
    }

    [Test]
    public async Task The_Welcome_Card_Shows_Again_When_Asked_For()
    {
        var (ctx, cut) = Render(Read(Welcome), again: true);
        await using var _ = ctx;

        await Assert.That(cut.FindAll(".welcome-card")).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Tip_The_Helm_Left_Before_Is_Not_Stored_As_Seen(bool whileReading)
    {
        var storage = new HeldKv();
        storage.Values[Welcome] = "1";
        var (ctx, cut) = Render(storage);
        await using var _ = ctx;
        var read = new TaskCompletionSource();
        if (whileReading) storage.Gate = read.Task;
        var shown = ShowTipAsync(cut);
        if (!whileReading) await shown;

        await ctx.DisposeComponentsAsync();
        read.SetResult();
        await shown;
        _time.Advance(TipStays);

        await Assert.That(storage.Values).DoesNotContainKey(Tip);
    }

    [Test]
    public async Task A_Storage_That_Cannot_Be_Read_Shows_Nothing()
    {
        var storage = new HeldKv { Gate = Task.FromException(new JSException("denied")) };
        var (ctx, cut) = Render(storage);
        await using var _ = ctx;

        await ShowTipAsync(cut);

        await Assert.That(cut.FindAll(".welcome-card, .touch-coachmark")).IsEmpty();
    }

    [Test]
    public async Task A_Card_Goes_Also_When_That_Cannot_Be_Stored()
    {
        var (ctx, cut) = Render(new FullKv());
        await using var _ = ctx;

        await cut.Find(".welcome-backdrop").ClickAsync(new());

        await Assert.That(cut.FindAll(".welcome-card")).IsEmpty();
    }

    /// <summary>Answers reads once <see cref="Gate"/> is done.</summary>
    private sealed class HeldKv : InMemoryKv
    {
        public Task Gate { get; set; } = Task.CompletedTask;

        public override async Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            await Gate;
            return await base.GetAsync(key, ct);
        }
    }
}
