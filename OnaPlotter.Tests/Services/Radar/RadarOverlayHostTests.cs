using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// Pins the app-wide radar host the manager drives: while no engine is
/// attached, starts and range pushes report "not delivered" so the manager
/// retries; while one is, every call and every spoke-state event goes
/// through it, and swapping engines moves both.
/// </summary>
public class RadarOverlayHostTests
{
    private static readonly RadarOverlayStartConfig Cfg = new(
        RadarId: "nav1", SpokeDataUrl: "wss://boat.local/spokes", SpokesPerRevolution: 2048,
        MaxSpokeLength: 1024, Range: 1852, Legend: null, Opacity: 0.5);

    private sealed class FakeHost : IRadarOverlayHost
    {
        public List<string> Calls { get; } = [];
        public bool StartResult { get; init; } = true;
        public bool RangeResult { get; init; } = true;
        public event Action<string, RadarStreamState>? SpokeStreamStateChanged;
        public int SubscriberCount => SpokeStreamStateChanged?.GetInvocationList().Length ?? 0;

        public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
        { Calls.Add($"start:{cfg.RadarId}"); return Task.FromResult(StartResult); }

        public Task StopOverlayAsync(string radarId, CancellationToken ct = default)
        { Calls.Add($"stop:{radarId}"); return Task.CompletedTask; }

        public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default)
        { Calls.Add($"range:{radarId}:{range}"); return Task.FromResult(RangeResult); }

        public Task<bool> UpdateAntennaOffsetAsync(string radarId, RadarAntennaOffset offset, CancellationToken ct = default)
        { Calls.Add($"offset:{radarId}:{offset.Forward}:{offset.Starboard}"); return Task.FromResult(RangeResult); }

        public void Raise(string radarId, RadarStreamState state) => SpokeStreamStateChanged?.Invoke(radarId, state);
    }

    [Test]
    public async Task Before_Attach_Start_And_Range_Report_Not_Delivered_And_Stop_Is_A_NoOp()
    {
        var sut = new RadarOverlayHost();

        await Assert.That(await sut.StartOverlayAsync(Cfg)).IsFalse();
        await Assert.That(await sut.UpdateRangeAsync("nav1", 3704)).IsFalse();
        await Assert.That(await sut.UpdateAntennaOffsetAsync("nav1", new(3, 1))).IsFalse();
        await sut.StopOverlayAsync("nav1");
        await Assert.That(sut.Inner).IsNull();
    }

    [Test]
    public async Task After_Attach_Calls_Go_To_The_Inner_Host_With_Its_Results()
    {
        var inner = new FakeHost { StartResult = true, RangeResult = false };
        var sut = new RadarOverlayHost();
        sut.Attach(inner);

        await Assert.That(await sut.StartOverlayAsync(Cfg)).IsTrue();
        await Assert.That(await sut.UpdateRangeAsync("nav1", 3704)).IsFalse();
        await Assert.That(await sut.UpdateAntennaOffsetAsync("nav1", new(3, 1))).IsFalse();
        await sut.StopOverlayAsync("nav1");

        await Assert.That(inner.Calls).IsEquivalentTo(new[] { "start:nav1", "range:nav1:3704", "offset:nav1:3:1", "stop:nav1" });
    }

    [Test]
    public async Task Start_Failure_Of_The_Inner_Host_Propagates()
    {
        var sut = new RadarOverlayHost();
        sut.Attach(new ThrowingHost());

        await Assert.That(async () => await sut.StartOverlayAsync(Cfg)).Throws<RadarOverlayException>();
    }

    [Test]
    public async Task Spoke_State_Events_Are_Forwarded()
    {
        var inner = new FakeHost();
        var sut = new RadarOverlayHost();
        var seen = new List<(string, RadarStreamState)>();
        sut.SpokeStreamStateChanged += (id, state) => seen.Add((id, state));
        sut.Attach(inner);

        inner.Raise("nav1", RadarStreamState.Live);

        await Assert.That(seen).IsEquivalentTo(new[] { ("nav1", RadarStreamState.Live) });
    }

    [Test]
    public void A_Spoke_State_Nobody_Listens_For_Is_Harmless()
    {
        var inner = new FakeHost();
        new RadarOverlayHost().Attach(inner);

        inner.Raise("nav1", RadarStreamState.Live);
    }

    [Test]
    public async Task Swapping_The_Inner_Host_Moves_Calls_And_Events()
    {
        // A map that starts brings its own host.
        var first = new FakeHost();
        var second = new FakeHost();
        var sut = new RadarOverlayHost();
        var seen = new List<string>();
        sut.SpokeStreamStateChanged += (id, state) => seen.Add($"{id}:{state}");
        sut.Attach(first);

        sut.Attach(second);
        await sut.StartOverlayAsync(Cfg);
        first.Raise("nav1", RadarStreamState.Stale);
        second.Raise("nav1", RadarStreamState.Live);

        await Assert.That(first.Calls).IsEmpty();
        await Assert.That(second.Calls).IsEquivalentTo(new[] { "start:nav1" });
        await Assert.That(seen).IsEquivalentTo(new[] { "nav1:Live" });
        await Assert.That(first.SubscriberCount).IsEqualTo(0);
        await Assert.That(sut.Inner).IsSameReferenceAs(second);
    }

    [Test]
    public async Task Reattaching_The_Same_Host_Keeps_One_Subscription()
    {
        var inner = new FakeHost();
        var sut = new RadarOverlayHost();
        int events = 0;
        sut.SpokeStreamStateChanged += (_, _) => events++;

        sut.Attach(inner);
        sut.Attach(inner);
        inner.Raise("nav1", RadarStreamState.Closed);

        await Assert.That(events).IsEqualTo(1);
        await Assert.That(inner.SubscriberCount).IsEqualTo(1);
    }

    [Test]
    public async Task Detached_It_Is_Quiet_Again_And_Holds_Nothing()
    {
        var inner = new FakeHost();
        var sut = new RadarOverlayHost();
        int events = 0;
        sut.SpokeStreamStateChanged += (_, _) => events++;
        sut.Attach(inner);

        sut.Detach(inner);
        inner.Raise("nav1", RadarStreamState.Live);

        await Assert.That(await sut.StartOverlayAsync(Cfg)).IsFalse();
        await Assert.That(inner.Calls).IsEmpty();
        await Assert.That(events).IsEqualTo(0);
        await Assert.That(inner.SubscriberCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_Page_That_Leaves_Late_Does_Not_Detach_The_Next_Pages_Engine()
    {
        var left = new FakeHost();
        var next = new FakeHost();
        var sut = new RadarOverlayHost();
        sut.Attach(left);
        sut.Attach(next);

        sut.Detach(left);

        await Assert.That(await sut.StartOverlayAsync(Cfg)).IsTrue();
        await Assert.That(next.Calls).IsEquivalentTo(new[] { "start:nav1" });
    }

    [Test]
    public async Task Manager_Retries_A_Start_That_Arrived_Before_Attach()
    {
        // Real wiring: the manager holds this host; a start before the
        // page's engine attached reports false, so the overlay is not
        // counted as running.
        var sut = new RadarOverlayHost();
        var inner = new FakeHost();

        bool beforeAttach = await sut.StartOverlayAsync(Cfg);
        sut.Attach(inner);
        bool afterAttach = await sut.StartOverlayAsync(Cfg);

        await Assert.That(beforeAttach).IsFalse();
        await Assert.That(afterAttach).IsTrue();
        await Assert.That(inner.Calls).IsEquivalentTo(new[] { "start:nav1" });
    }

    private sealed class ThrowingHost : IRadarOverlayHost
    {
        public event Action<string, RadarStreamState>? SpokeStreamStateChanged { add { } remove { } }
        public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
            => throw new RadarOverlayException("boom");
        public Task StopOverlayAsync(string radarId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> UpdateAntennaOffsetAsync(string radarId, RadarAntennaOffset offset, CancellationToken ct = default)
            => Task.FromResult(false);
    }
}
