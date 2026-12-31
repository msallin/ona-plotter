using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="OriginLinks"/> on its own: origin ids, going offline after
/// <see cref="OriginLinks.OfflineAfterFailures"/> status 0 failures in a
/// row, the probe's grid and backoff, demands, lost probes, the
/// held-in-view set, and the wakes it reports. The behaviour through the
/// frame is in <see cref="MapFrameLinkTests"/> and
/// <see cref="MapFrameProbeTests"/>.
/// </summary>
public class OriginLinksTests
{
    private const string Local = "http://signalk.local:3000/charts/{z}/{x}/{y}.png";
    private const string Weather = "https://weather.example.com/{z}/{x}/{y}.png";
    private static readonly TileKey A = new(1, new TileId(12, 2000, 1500));
    private static readonly TileKey B = new(1, new TileId(12, 2001, 1500));
    private static readonly TileKey C = new(2, new TileId(12, 2000, 1501));

    // Phase 0, so the grid points are multiples of 30 s.
    private static OriginLinks Make()
    {
        var cache = new TileCache(new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3));
        return new OriginLinks(new TileRetryPolicy(cache, 0));
    }

    // Origin 0 offline after five status 0 failures at `at`.
    private static OriginLinks Offline(double at = 100)
    {
        var links = Make();
        links.IdOf(Local);
        for (int i = 0; i < OriginLinks.OfflineAfterFailures; i++) links.OnZeroFailure(0, A, at);
        return links;
    }

    // Arms origin 0 at `now`, holds `held` (visible, never failed) and
    // ends the pass; returns the probe sent, if any.
    private static TileKey? Probe(OriginLinks links, double now, params TileKey[] held)
    {
        if (!links.ArmDueProbes(now)) return null;
        links.BeginPass();
        foreach (var key in held) links.Hold(0, key, key.Tile.X - 1999, 4096, neverFailed: true, visible: true);
        return links.EndPass(0, now, out var probe) ? probe : null;
    }

    [Test]
    public async Task IdOf_OneIdPerOrigin_InOrderOfFirstSight()
    {
        var links = Make();
        await Assert.That(links.IdOf(Local)).IsEqualTo(0);
        await Assert.That(links.IdOf(Weather)).IsEqualTo(1);
        await Assert.That(links.IdOf("http://SIGNALK.local:3000/other/{z}/{x}/{y}")).IsEqualTo(0);
        await Assert.That(links.Count).IsEqualTo(2);
        await Assert.That(links.IsOffline(1)).IsFalse();
    }

    [Test]
    public async Task OnZeroFailure_TheFifthInARow_GoesOffline_AnAnswerInBetweenResets()
    {
        var links = Make();
        links.IdOf(Local);
        for (int i = 1; i < OriginLinks.OfflineAfterFailures; i++)
            await Assert.That(links.OnZeroFailure(0, A, 100)).IsFalse();
        await Assert.That(links.OnAnswer(0)).IsFalse();
        for (int i = 1; i < OriginLinks.OfflineAfterFailures; i++) links.OnZeroFailure(0, A, 100);
        await Assert.That(links.IsOffline(0)).IsFalse();
        await Assert.That(links.OnZeroFailure(0, A, 100)).IsTrue();
        await Assert.That(links.IsOffline(0)).IsTrue();
        // Offline, a failure that is not the probe changes nothing.
        await Assert.That(links.OnZeroFailure(0, B, 200)).IsFalse();
    }

    [Test]
    public async Task Probes_BackOffOnTheGrid_ToFourMinutes()
    {
        // Gone offline at 100 ms: probes at 30, 60, 120, 240, 480, 720 s
        // when each fails at once.
        var links = Offline();
        await Assert.That(links.WakeFor(0, 5000)).IsEqualTo(30_000.0);
        double[] due = [30_000, 60_000, 120_000, 240_000, 480_000, 720_000];
        for (int i = 0; i < due.Length; i++)
        {
            await Assert.That(Probe(links, due[i] - 1, A)).IsNull();
            await Assert.That(Probe(links, due[i], A)).IsEqualTo(A);
            // In flight: nothing wakes for it.
            await Assert.That(links.WakeFor(0, 5000)).IsEqualTo(double.PositiveInfinity);
            links.OnZeroFailure(0, A, due[i] + 100);
            if (i + 1 < due.Length) await Assert.That(links.WakeFor(0, 5000)).IsEqualTo(due[i + 1]);
        }
    }

    [Test]
    public async Task AnAnswer_EndsTheSpell_AndTheNextSpellStartsAfresh()
    {
        var links = Offline();
        Probe(links, 30_000, A);
        await Assert.That(links.OnAnswer(0)).IsTrue();
        await Assert.That(links.IsOffline(0)).IsFalse();
        await Assert.That(links.WakeFor(0, 5000)).IsEqualTo(5000.0);
        await Assert.That(links.HeldWakeMs()).IsEqualTo(double.PositiveInfinity);
        // A second answer ends nothing.
        await Assert.That(links.OnAnswer(0)).IsFalse();
        // A new spell owes nothing to the old one's probe: the first probe
        // is the next grid point, not 30 s after the last one sent.
        for (int i = 0; i < OriginLinks.OfflineAfterFailures; i++) links.OnZeroFailure(0, A, 40_000);
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(60_000.0);
    }

    [Test]
    public async Task OnNetworkOnline_EndsTheSpell_AndRestartsTheCount()
    {
        var links = Make();
        links.IdOf(Local);
        for (int i = 1; i < OriginLinks.OfflineAfterFailures; i++) links.OnZeroFailure(0, A, 100);
        await Assert.That(links.OnNetworkOnline(0)).IsFalse();
        await Assert.That(links.OnZeroFailure(0, A, 100)).IsFalse();
        var offline = Offline();
        await Assert.That(offline.OnNetworkOnline(0)).IsTrue();
        await Assert.That(offline.IsOffline(0)).IsFalse();
    }

    [Test]
    public async Task ADemand_BringsTheProbeToTheNext30sPoint_AndIsServedByAFreshTile()
    {
        // Backed off to 240 s; a new visible tile held at 130 s makes a
        // demand: the next probe at 150 s, and it is that tile, not the
        // nearer old one.
        var links = Offline();
        foreach (double t in new double[] { 30_000, 60_000, 120_000 })
        {
            Probe(links, t, A);
            links.OnZeroFailure(0, A, t + 100);
        }
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(240_000.0);
        links.BeginPass();
        links.Hold(0, A, 0.1, 4096, neverFailed: false, visible: true);
        links.Hold(0, B, 4, 4096, neverFailed: true, visible: true);
        await Assert.That(links.EndPass(0, 130_000, out _)).IsFalse();
        await Assert.That(links.HasDemand(0)).IsTrue();
        await Assert.That(links.HeldWakeMs()).IsEqualTo(150_000.0);
        links.ArmDueProbes(150_000);
        links.BeginPass();
        links.Hold(0, A, 0.1, 4096, neverFailed: false, visible: true);
        links.Hold(0, B, 4, 4096, neverFailed: true, visible: true);
        await Assert.That(links.EndPass(0, 150_000, out var probe)).IsTrue();
        await Assert.That(probe).IsEqualTo(B);
        await Assert.That(links.HasDemand(0)).IsFalse();
    }

    [Test]
    public async Task AProbeTimeFindingNothingPending_DropsTheDemand()
    {
        var links = Offline();
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: true, visible: true);
        links.EndPass(0, 1_000, out _);
        await Assert.That(links.HasDemand(0)).IsTrue();

        links.ArmDueProbes(30_000);
        links.BeginPass();
        links.EndPass(0, 30_000, out _);
        links.DisarmUnserved(30_000);

        await Assert.That(links.HasDemand(0)).IsFalse();
    }

    [Test]
    public async Task NoDemand_FromARingTile_ATileHeldBefore_OrOneThatFailed()
    {
        var links = Offline();
        links.NoteHeldInView(0, A);
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: true, visible: true);    // held before
        links.Hold(0, B, 0, 4096, neverFailed: true, visible: false);   // ring
        links.Hold(0, C, 0, 4096, neverFailed: false, visible: true);   // failed
        links.EndPass(0, 1000, out _);
        await Assert.That(links.HasDemand(0)).IsFalse();
        // Held tiles still wake for the probe.
        await Assert.That(links.HeldWakeMs()).IsEqualTo(30_000.0);
        // A tile that left the retained set is forgotten: new when back.
        links.ForgetUnretained(_ => true);
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: true, visible: true);
        links.EndPass(0, 2000, out _);
        await Assert.That(links.HasDemand(0)).IsTrue();
    }

    [Test]
    public async Task ADemandWhileTheProbeIsInFlight_IsNotBackedOff_ButTheLevelRises()
    {
        var links = Offline();
        Probe(links, 30_000, A);
        links.BeginPass();
        links.Hold(0, B, 1, 4096, neverFailed: true, visible: true);
        links.EndPass(0, 40_000, out _);
        links.OnZeroFailure(0, A, 40_100);
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(60_000.0);
        // Served at 60 s and failed: the level (3 now) gives 120 s spacing
        // from the grid of 120 s.
        Probe(links, 60_000, B);
        links.OnZeroFailure(0, B, 60_100);
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(120_000.0);
        // The same after a longer backoff, and the demand once served is
        // not one again.
        Probe(links, 120_000, A);
        links.BeginPass();
        links.Hold(0, C, 1, 4096, neverFailed: true, visible: true);
        links.EndPass(0, 125_000, out _);
        await Assert.That(links.OnZeroFailure(0, A, 125_100)).IsFalse();
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(150_000.0);
        Probe(links, 150_000, C);
        links.OnZeroFailure(0, C, 150_100);
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(240_000.0);
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: false, visible: true);
        links.EndPass(0, 160_000, out _);
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(240_000.0);
    }

    [Test]
    public async Task ANewSpell_CarriesNothingOverFromTheLastOne()
    {
        var links = Offline();
        links.ArmDueProbes(30_000);
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: true, visible: true);
        links.OnAnswer(0);
        for (int i = 0; i < OriginLinks.OfflineAfterFailures; i++) links.OnZeroFailure(0, A, 40_000);
        await Assert.That(links.HasDemand(0)).IsFalse();
        await Assert.That(links.IsArmed(0)).IsFalse();
        await Assert.That(links.HeldWakeMs()).IsEqualTo(double.PositiveInfinity);
        links.BeginPass();
        await Assert.That(links.EndPass(0, 70_000, out _)).IsFalse();
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(60_000.0);
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: true, visible: true);
        await Assert.That(links.HasDemand(0)).IsTrue();
    }

    [Test]
    public async Task ADemandWhoseTilesLeftTheView_IsDropped()
    {
        var links = Offline();
        links.BeginPass();
        links.Hold(0, B, 0, 4096, neverFailed: true, visible: true);
        links.EndPass(0, 1000, out _);
        links.ArmDueProbes(30_000);
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: false, visible: true);
        await Assert.That(links.EndPass(0, 30_000, out var probe)).IsTrue();
        await Assert.That(probe).IsEqualTo(A);
        await Assert.That(links.HasDemand(0)).IsFalse();
    }

    [Test]
    public async Task ALostProbe_IsFollowedAtTheNext30sPoint_AtLeast30sAfterTheLastSent()
    {
        var links = Offline();
        Probe(links, 30_000, A);
        links.ForgetProbe(B, 31_000);
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(double.PositiveInfinity);
        links.ForgetProbe(A, 31_000);
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(60_000.0);
        // Lost with the context, the same rule.
        Probe(links, 60_000, A);
        links.LoseProbes(95_000);
        await Assert.That(links.WakeFor(0, 0)).IsEqualTo(120_000.0);
    }

    [Test]
    public async Task AProbeTimeFindingNothingPending_StopsTheWakes()
    {
        var links = Offline();
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: false, visible: true);
        links.EndPass(0, 1000, out _);
        await Assert.That(links.HeldWakeMs()).IsEqualTo(30_000.0);
        await Assert.That(links.ArmDueProbes(30_000)).IsTrue();
        await Assert.That(links.IsArmed(0)).IsTrue();
        links.BeginPass();
        await Assert.That(links.EndPass(0, 30_000, out _)).IsFalse();
        links.DisarmUnserved(30_000);
        await Assert.That(links.IsArmed(0)).IsFalse();
        await Assert.That(links.HeldWakeMs()).IsEqualTo(double.PositiveInfinity);
    }

    [Test]
    public async Task TheNearestAcrossCharts_IsTheProbe_InWorldUnits()
    {
        // C at z13 is 3 tiles off (1.5 z12 tiles), A at z12 2 tiles off.
        var links = Offline();
        links.ArmDueProbes(30_000);
        links.BeginPass();
        links.Hold(0, A, 4, 4096, neverFailed: false, visible: true);
        links.Hold(0, C, 9, 8192, neverFailed: false, visible: true);
        await Assert.That(links.EndPass(0, 30_000, out var probe)).IsTrue();
        await Assert.That(probe).IsEqualTo(C);
    }

    [Test]
    public async Task AnOnlineOrigin_IgnoresHeldInViewNotes_AndArmsNothing()
    {
        var links = Make();
        links.IdOf(Local);
        links.NoteHeldInView(0, A);
        await Assert.That(links.ArmDueProbes(1e9)).IsFalse();
        for (int i = 0; i < OriginLinks.OfflineAfterFailures; i++) links.OnZeroFailure(0, B, 100);
        links.BeginPass();
        links.Hold(0, A, 0, 4096, neverFailed: true, visible: true);
        links.EndPass(0, 1000, out _);
        await Assert.That(links.HasDemand(0)).IsTrue();
    }
}
