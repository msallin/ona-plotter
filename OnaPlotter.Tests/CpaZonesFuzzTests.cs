using OnaPlotter.Utilities;
using static OnaPlotter.Utilities.Cpa;

namespace OnaPlotter.Tests;

/// <summary>
/// Property-based fuzz of <see cref="CpaZones.Assess"/> over passages from
/// random encounter geometry (<see cref="Cpa.ComputePassage"/>), so every
/// passage is one a real pair of boats can produce. Seeded: a failure
/// reproduces.
/// </summary>
public class CpaZonesFuzzTests
{
    private const int Iterations = 20_000;
    private const int Seed = 0x0C9A_2026;
    private const double MPerDeg = 111_320.0;

    private static readonly CpaZones.ZoneSet[] Sets =
    [
        CpaZones.Harbour, CpaZones.Coastal, CpaZones.Offshore,
        CpaZones.Harbour.CapTo(CpaZones.Harbour), CpaZones.Offshore.CapTo(CpaZones.Harbour),
        CpaZones.Custom(0.3, 8, 0.1, 4),
    ];

    /// <summary>Random encounter within ~3 km at speeds up to 25 kn; a
    /// fifth of own ships and targets are stopped.</summary>
    private static IEnumerable<(Passage P, CpaZones.ZoneSet Z)> Encounters()
    {
        var rng = new Random(Seed);
        int produced = 0;
        for (int i = 0; i < Iterations; i++)
        {
            double ownSog = rng.NextDouble() < 0.2 ? rng.NextDouble() * 0.3 : rng.NextDouble() * 13;
            double tgtSog = rng.NextDouble() < 0.2 ? rng.NextDouble() * 0.3 : rng.NextDouble() * 13;
            var own = PrecomputeOwn(10, 20, rng.NextDouble() * 2 * Math.PI, ownSog)!.Value;
            double north = (rng.NextDouble() * 2 - 1) * 3000, east = (rng.NextDouble() * 2 - 1) * 3000;
            var p = ComputePassage(own, 10 + north / MPerDeg, 20 + east / (MPerDeg * Math.Cos(10 * Math.PI / 180)),
                rng.NextDouble() * 2 * Math.PI, tgtSog);
            if (p is null) continue;
            produced++;
            yield return (p.Value, Sets[rng.Next(Sets.Length)]);
        }
        if (produced < Iterations / 2) throw new InvalidOperationException($"only {produced} passages");
    }

    [Test]
    public async Task Hysteresis_IsMonotoneInTheCurrentLevel()
    {
        var failures = new List<string>();
        // Holding never lowers what a fresh target would get, and a higher
        // current level never yields a lower result.
        foreach (var (p, z) in Encounters())
        {
            var none = CpaZones.Assess(z, p, Threat.None);
            var warn = CpaZones.Assess(z, p, Threat.Warn);
            var alarm = CpaZones.Assess(z, p, Threat.Alarm);
            if (!(none <= warn && warn <= alarm))
                failures.Add($"not monotone: {none}/{warn}/{alarm} for {p} in {z}");
            if (warn == Threat.Alarm && none != Threat.Alarm)
                failures.Add($"a held warning promoted itself: {p} in {z}");
        }
        await Assert.That(failures).IsEmpty();
    }

    [Test]
    public async Task NeverRaisesBeyondReleaseLimits()
    {
        var failures = new List<string>();
        // Beyond 1.2x the warning distance, or past the hold window, a
        // target is quiet whatever it was.
        foreach (var (p, z) in Encounters())
        {
            double cpaM = p.CpaNm * 1852, tcpaS = p.TcpaMin * 60;
            bool far = cpaM > z.Warn.CpaM * CpaZones.ReleaseFactor;
            bool late = tcpaS > z.Warn.TcpaS * CpaZones.ReleaseFactor
                && (p.Bow is not { } b || b.TimeS > z.Warn.TcpaS * CpaZones.ReleaseFactor);
            bool gone = tcpaS < -CpaZones.ReleaseAfterCpaS;
            if ((far || late || gone) && CpaZones.Assess(z, p, Threat.Alarm) != Threat.None)
                failures.Add($"held beyond the release limits: {p} in {z}");
        }
        await Assert.That(failures).IsEmpty();
    }

    [Test]
    public async Task InsidePassingDistance_AlwaysRaises_WhicheverSide()
    {
        var failures = new List<string>();
        foreach (var (p, z) in Encounters())
        {
            double cpaM = p.CpaNm * 1852, tcpaS = p.TcpaMin * 60;
            if (tcpaS < 0) continue;
            var fresh = CpaZones.Assess(z, p, Threat.None);
            if (cpaM <= Math.Min(z.PassingM, z.Alarm.CpaM) && tcpaS <= z.Alarm.TcpaS && fresh != Threat.Alarm)
                failures.Add($"close pass not alarmed: {p} in {z}");
            if (cpaM <= Math.Min(z.PassingM, z.Warn.CpaM) && tcpaS <= z.Warn.TcpaS && fresh == Threat.None)
                failures.Add($"close pass not warned: {p} in {z}");
        }
        await Assert.That(failures).IsEmpty();
    }

    [Test]
    public async Task CrossingAhead_InsideZone_AlwaysRaises()
    {
        var failures = new List<string>();
        foreach (var (p, z) in Encounters())
        {
            if (p.Bow is not { } b || b.DistanceM <= 0 || b.TimeS < 0 || p.TcpaMin < 0) continue;
            if (b.DistanceM <= z.Alarm.CpaM && b.TimeS <= z.Alarm.TcpaS
                && CpaZones.Assess(z, p, Threat.None) != Threat.Alarm)
                failures.Add($"crossing ahead not alarmed: {p} in {z}");
        }
        await Assert.That(failures).IsEmpty();
    }

    [Test]
    public async Task BowCrossing_NeverCloserThanCpa()
    {
        var failures = new List<string>();
        // The separation at the crossing is |distance|, which can't beat
        // the closest approach: the zones rely on it.
        foreach (var (p, _) in Encounters())
        {
            if (p.Bow is { } b && Math.Abs(b.DistanceM) < p.CpaNm * 1852 - 0.01)
                failures.Add($"bow crossing inside the CPA: {p}");
        }
        await Assert.That(failures).IsEmpty();
    }
}
