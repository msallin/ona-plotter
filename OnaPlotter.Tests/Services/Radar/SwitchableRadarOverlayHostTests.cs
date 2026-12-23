using OnaPlotter.Engine.Radar;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// Pins the app-wide radar host the manager drives: before an engine
/// attaches its host, starts and range pushes report "not delivered" so
/// the manager retries; afterwards every call and every spoke-state event
/// goes through the attached host, and swapping hosts moves both.
/// </summary>
public class SwitchableRadarOverlayHostTests
{
    private static readonly RadarOverlayStartConfig Cfg = new(
        RadarId: "nav1", SpokeDataUrl: "wss://boat.local/spokes", SpokesPerRevolution: 2048,
        MaxSpokeLength: 1024, Range: 1852, Legend: null, Opacity: 0.5);

    private sealed class FakeHost : IRadarOverlayHost
    {
        public List<string> Calls { get; } = [];
        public bool StartResult { get; init; } = true;
        public bool RangeResult { get; init; } = true;
        public string? Unavailable { get; init; }
        public event Action<string, string>? SpokeStreamStateChanged;
        public int SubscriberCount => SpokeStreamStateChanged?.GetInvocationList().Length ?? 0;

        public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
        { Calls.Add($"start:{cfg.RadarId}"); return Task.FromResult(StartResult); }

        public Task StopOverlayAsync(string radarId, CancellationToken ct = default)
        { Calls.Add($"stop:{radarId}"); return Task.CompletedTask; }

        public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default)
        { Calls.Add($"range:{radarId}:{range}"); return Task.FromResult(RangeResult); }

        public void Raise(string radarId, string state) => SpokeStreamStateChanged?.Invoke(radarId, state);
    }

    [Test]
    public async Task Before_Attach_Start_And_Range_Report_Not_Delivered_And_Stop_Is_A_NoOp()
    {
        var sut = new SwitchableRadarOverlayHost();

        await Assert.That(await sut.StartOverlayAsync(Cfg)).IsFalse();
        await Assert.That(await sut.UpdateRangeAsync("nav1", 3704)).IsFalse();
        await sut.StopOverlayAsync("nav1");
        await Assert.That(sut.Inner).IsNull();
    }

    [Test]
    public async Task After_Attach_Calls_Go_To_The_Inner_Host_With_Its_Results()
    {
        var inner = new FakeHost { StartResult = true, RangeResult = false };
        var sut = new SwitchableRadarOverlayHost();
        sut.Attach(inner);

        await Assert.That(await sut.StartOverlayAsync(Cfg)).IsTrue();
        await Assert.That(await sut.UpdateRangeAsync("nav1", 3704)).IsFalse();
        await sut.StopOverlayAsync("nav1");

        await Assert.That(inner.Calls).IsEquivalentTo(new[] { "start:nav1", "range:nav1:3704", "stop:nav1" });
    }

    [Test]
    public async Task Start_Failure_Of_The_Inner_Host_Propagates()
    {
        var sut = new SwitchableRadarOverlayHost();
        sut.Attach(new ThrowingHost());

        await Assert.That(async () => await sut.StartOverlayAsync(Cfg)).Throws<RadarOverlayException>();
    }

    [Test]
    public async Task Spoke_State_Events_Are_Forwarded()
    {
        var inner = new FakeHost();
        var sut = new SwitchableRadarOverlayHost();
        var seen = new List<(string, string)>();
        sut.SpokeStreamStateChanged += (id, state) => seen.Add((id, state));
        sut.Attach(inner);

        inner.Raise("nav1", SpokeStreamState.Live);

        await Assert.That(seen).IsEquivalentTo(new[] { ("nav1", SpokeStreamState.Live) });
    }

    [Test]
    public async Task Swapping_The_Inner_Host_Moves_Calls_And_Events()
    {
        // Engine switch: the GL engine's host replaces the JS host.
        var first = new FakeHost();
        var second = new FakeHost();
        var sut = new SwitchableRadarOverlayHost();
        var seen = new List<string>();
        sut.SpokeStreamStateChanged += (id, state) => seen.Add($"{id}:{state}");
        sut.Attach(first);

        sut.Attach(second);
        await sut.StartOverlayAsync(Cfg);
        first.Raise("nav1", SpokeStreamState.Stale);
        second.Raise("nav1", SpokeStreamState.Live);

        await Assert.That(first.Calls).IsEmpty();
        await Assert.That(second.Calls).IsEquivalentTo(new[] { "start:nav1" });
        await Assert.That(seen).IsEquivalentTo(new[] { "nav1:live" });
        await Assert.That(first.SubscriberCount).IsEqualTo(0);
        await Assert.That(sut.Inner).IsSameReferenceAs(second);
    }

    [Test]
    public async Task Reattaching_The_Same_Host_Keeps_One_Subscription()
    {
        // Every Map page mount re-attaches the singleton JS host.
        var inner = new FakeHost();
        var sut = new SwitchableRadarOverlayHost();
        int events = 0;
        sut.SpokeStreamStateChanged += (_, _) => events++;

        sut.Attach(inner);
        sut.Attach(inner);
        inner.Raise("nav1", SpokeStreamState.Closed);

        await Assert.That(events).IsEqualTo(1);
        await Assert.That(inner.SubscriberCount).IsEqualTo(1);
    }

    [Test]
    public async Task Attach_Null_Throws()
    {
        var sut = new SwitchableRadarOverlayHost();
        await Assert.That(() => sut.Attach(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Manager_Retries_A_Start_That_Arrived_Before_Attach()
    {
        // Real wiring: the manager holds the switchable host; a start
        // before the page attached the JS host reports false, so the
        // overlay is not counted as running.
        var sut = new SwitchableRadarOverlayHost();
        var inner = new FakeHost();

        bool beforeAttach = await sut.StartOverlayAsync(Cfg);
        sut.Attach(inner);
        bool afterAttach = await sut.StartOverlayAsync(Cfg);

        await Assert.That(beforeAttach).IsFalse();
        await Assert.That(afterAttach).IsTrue();
        await Assert.That(inner.Calls).IsEquivalentTo(new[] { "start:nav1" });
    }

    [Test]
    public async Task Unavailable_Is_The_Attached_Hosts_And_Unknown_Before_Attach()
    {
        // Not attached yet is "not ready", never "this engine has no radar".
        var sut = new SwitchableRadarOverlayHost();
        await Assert.That(sut.Unavailable).IsNull();

        sut.Attach(new FakeHost { Unavailable = "no radar here" });
        await Assert.That(sut.Unavailable).IsEqualTo("no radar here");

        sut.Attach(new FakeHost());
        await Assert.That(sut.Unavailable).IsNull();
    }

    private sealed class ThrowingHost : IRadarOverlayHost
    {
        public string? Unavailable => null;
        public event Action<string, string>? SpokeStreamStateChanged { add { } remove { } }
        public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
            => throw new RadarOverlayException("boom");
        public Task StopOverlayAsync(string radarId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default) => Task.FromResult(false);
    }
}
