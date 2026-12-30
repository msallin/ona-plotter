using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Property-based fuzz tests for <see cref="Colregs"/>. Hand-picked cases
/// live in <see cref="ColregsTests"/>; this file pins invariants under
/// random encounter geometries (latitude / longitude / COG / SOG sweeps).
///
/// <para>The high-value invariants the popup label depends on:
/// reciprocity (swapping own/target maps Overtaking <-> BeingOvertaken),
/// NaN/Infinity short-circuits to Indeterminate, and the give-way role
/// is always consistent with the category (no Crossing-FromStarboard
/// labelled StandOn, etc.).</para>
/// </summary>
public class ColregsFuzzTests
{
    private const int Iterations = 2000;
    private const int Seed = unchecked((int)0x80_C0_18_42);
    private const double MaxSogMs = 25.0;
    private const double Stopped = 0.2;     // below Cpa.StationaryMs

    [Test]
    public async Task Classify_RandomInputs_ReturnsConsistentRoleForCategory()
    {
        // Pin the per-category role: every category has exactly one role
        // mapping. A regression that flipped (e.g. Overtaking is now
        // StandOn) would silently mis-label the helm's duty in a way
        // the watch would only catch when comparing against the
        // chartplotter on another boat.
        var rng = new Random(Seed);
        for (int i = 0; i < Iterations; i++)
        {
            var r = Colregs.Classify(
                rng.NextDouble() * 60.0 - 30.0, rng.NextDouble() * 60.0 - 30.0,
                rng.NextDouble() * Math.PI * 2.0, Stopped + rng.NextDouble() * MaxSogMs,
                rng.NextDouble() * 60.0 - 30.0, rng.NextDouble() * 60.0 - 30.0,
                rng.NextDouble() * Math.PI * 2.0, Stopped + rng.NextDouble() * MaxSogMs);

            // Role/Category contract:
            //   HeadOn -> GiveWay (Rule 14: each turns starboard,
            //     but UI labels both as GiveWay since neither stands on)
            //   Overtaking -> GiveWay (Rule 13)
            //   BeingOvertaken -> StandOn (Rule 13 from the other side)
            //   CrossingFromStarboard -> GiveWay (Rule 15)
            //   CrossingFromPort -> StandOn (Rule 17)
            //   Indeterminate -> None
            switch (r.Category)
            {
                case Colregs.Category.HeadOn:
                case Colregs.Category.Overtaking:
                case Colregs.Category.CrossingFromStarboard:
                    await Assert.That(r.Role).IsEqualTo(Colregs.Role.GiveWay);
                    break;
                case Colregs.Category.BeingOvertaken:
                case Colregs.Category.CrossingFromPort:
                    await Assert.That(r.Role).IsEqualTo(Colregs.Role.StandOn);
                    break;
                case Colregs.Category.Indeterminate:
                    await Assert.That(r.Role).IsEqualTo(Colregs.Role.None);
                    break;
            }
        }
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    public async Task Classify_ANonFiniteInput_IsIndeterminate(double bad)
    {
        var rng = new Random(Seed ^ 1);
        for (int i = 0; i < 400; i++)
        {
            double[] args = [
                rng.NextDouble() * 60.0 - 30.0, rng.NextDouble() * 60.0 - 30.0,
                rng.NextDouble() * Math.PI * 2.0, Stopped + rng.NextDouble() * MaxSogMs,
                rng.NextDouble() * 60.0 - 30.0, rng.NextDouble() * 60.0 - 30.0,
                rng.NextDouble() * Math.PI * 2.0, Stopped + rng.NextDouble() * MaxSogMs,
            ];
            args[i % args.Length] = bad;
            var r = Colregs.Classify(args[0], args[1], args[2], args[3], args[4], args[5], args[6], args[7]);
            if (r.Category != Colregs.Category.Indeterminate || r.Role != Colregs.Role.None)
                Assert.Fail($"{r.Category}, {r.Role} with input {i % args.Length} = {bad}");
        }
        await Task.CompletedTask;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Classify_AStationaryVessel_IsIndeterminate(bool own)
    {
        // The rules assume that both vessels are under way: a drifting boat
        // must not be named stand-on because it is being overtaken, and a
        // stationary target must not pin a duty.
        var rng = new Random(Seed ^ 3);
        for (int i = 0; i < 500; i++)
        {
            double moving = 5.0 + rng.NextDouble() * MaxSogMs;
            var r = Colregs.Classify(
                rng.NextDouble() * 60.0 - 30.0, rng.NextDouble() * 60.0 - 30.0,
                rng.NextDouble() * Math.PI * 2.0, own ? Stopped : moving,
                rng.NextDouble() * 60.0 - 30.0, rng.NextDouble() * 60.0 - 30.0,
                rng.NextDouble() * Math.PI * 2.0, own ? moving : Stopped);
            await Assert.That(r.Category).IsEqualTo(Colregs.Category.Indeterminate);
        }
    }

    [Test]
    public async Task Classify_OvertakingAndBeingOvertakenAreReciprocal()
    {
        // For aligned-heading encounters where one boat is faster, the
        // classification from "own's" point of view should mirror the
        // reverse from "target's". The any-heading version of this
        // invariant is Classify_Rule13_ReciprocalForAnyHeadings. I.e. Classify(own, target) =
        // Overtaking implies Classify(target, own) = BeingOvertaken
        // (and vice versa). Walk the same encounter twice with swapped
        // roles to pin this.
        var rng = new Random(Seed ^ 5);
        int matched = 0;
        for (int i = 0; i < Iterations; i++)
        {
            // Same heading +/- small jitter so we land in the
            // headingDiff < 22.5 branch.
            double cog = rng.NextDouble() * Math.PI * 2.0;
            double cogJitter = (rng.NextDouble() - 0.5) * 0.1;       // ~6 degrees max
            double sogA = 5.0 + rng.NextDouble() * 10.0;
            double sogB = 5.0 + rng.NextDouble() * 10.0;
            double latA = rng.NextDouble() * 1.0 - 0.5;
            double lonA = rng.NextDouble() * 1.0 - 0.5;
            // Place B somewhere along A's heading axis (0.01 deg ~ 1 km)
            double dist = (rng.NextDouble() - 0.5) * 0.05;            // can be ahead or astern
            double latB = latA + Math.Cos(cog) * dist;
            double lonB = lonA + Math.Sin(cog) * dist;

            var r1 = Colregs.Classify(latA, lonA, cog, sogA, latB, lonB, cog + cogJitter, sogB);
            var r2 = Colregs.Classify(latB, lonB, cog + cogJitter, sogB, latA, lonA, cog, sogA);

            if (r1.Category == Colregs.Category.Overtaking)
            {
                matched++;
                await Assert.That(r2.Category)
                    .IsEqualTo(Colregs.Category.BeingOvertaken)
                    .Because("if A is overtaking B, B sees A as catching up from astern");
                await Assert.That(r1.Role).IsEqualTo(Colregs.Role.GiveWay);
                await Assert.That(r2.Role).IsEqualTo(Colregs.Role.StandOn);
            }
            else if (r1.Category == Colregs.Category.BeingOvertaken)
            {
                matched++;
                await Assert.That(r2.Category)
                    .IsEqualTo(Colregs.Category.Overtaking);
            }
        }
        await Assert.That(matched).IsGreaterThan(20)
            .Because("the random walk should hit the overtaking branch sometimes");
    }

    [Test]
    public async Task Classify_Rule13_ReciprocalForAnyHeadings()
    {
        // Rule 13 depends only on where each vessel sits relative to the
        // other's heading and whether range is closing, not on heading
        // alignment. Across random geometry: A overtaking B iff B sees
        // itself being overtaken by A, and the overtaker is always more
        // than 22.5 deg abaft the overtaken vessel's beam.
        var rng = new Random(Seed ^ 13);
        int overtaking = 0;
        for (int i = 0; i < Iterations; i++)
        {
            double cogA = rng.NextDouble() * Math.PI * 2.0;
            double cogB = rng.NextDouble() * Math.PI * 2.0;
            double sogA = 1.0 + rng.NextDouble() * 10.0;
            double sogB = 1.0 + rng.NextDouble() * 10.0;
            double latA = rng.NextDouble() - 0.5, lonA = rng.NextDouble() - 0.5;
            double brg = rng.NextDouble() * Math.PI * 2.0;
            double off = 0.002 + rng.NextDouble() * 0.02;
            double latB = latA + Math.Cos(brg) * off;
            double lonB = lonA + Math.Sin(brg) * off / Math.Cos(latA * Math.PI / 180);

            var r1 = Colregs.Classify(latA, lonA, cogA, sogA, latB, lonB, cogB, sogB);
            var r2 = Colregs.Classify(latB, lonB, cogB, sogB, latA, lonA, cogA, sogA);

            if (r1.Category == Colregs.Category.Overtaking)
            {
                overtaking++;
                await Assert.That(r2.Category).IsEqualTo(Colregs.Category.BeingOvertaken);
                // Bearing of A from B, relative to B's heading.
                double relFromB = Norm360Deg((brg + Math.PI - cogB) * 180 / Math.PI);
                await Assert.That(relFromB).IsGreaterThan(112.0).And.IsLessThan(248.0);
            }
            if (r2.Category == Colregs.Category.Overtaking)
                await Assert.That(r1.Category).IsEqualTo(Colregs.Category.BeingOvertaken);
        }
        await Assert.That(overtaking).IsGreaterThan(20)
            .Because("the random walk should hit Rule 13 sometimes");
    }

    [Test]
    public async Task Classify_AClosingVessel_AlwaysHasACategory()
    {
        // One without a category would alarm without a duty.
        var rng = new Random(Seed ^ 17);
        int closing = 0;
        for (int i = 0; i < Iterations; i++)
        {
            double ownCog = rng.NextDouble() * Math.PI * 2.0, tgtCog = rng.NextDouble() * Math.PI * 2.0;
            double ownSog = 1.0 + rng.NextDouble() * 10.0, tgtSog = 1.0 + rng.NextDouble() * 10.0;
            double north = rng.NextDouble() * 4000 - 2000, east = rng.NextDouble() * 4000 - 2000;
            // The range a second later, on a plane at the equator.
            double northNext = north + tgtSog * Math.Cos(tgtCog) - ownSog * Math.Cos(ownCog);
            double eastNext = east + tgtSog * Math.Sin(tgtCog) - ownSog * Math.Sin(ownCog);
            if (Math.Sqrt(northNext * northNext + eastNext * eastNext) > Math.Sqrt(north * north + east * east) - 0.05)
                continue;

            closing++;
            var r = Colregs.Classify(0, 0, ownCog, ownSog,
                north / GeoMath.MetersPerDegree, east / GeoMath.MetersPerDegree, tgtCog, tgtSog);
            if (r.Category == Colregs.Category.Indeterminate)
                Assert.Fail($"seed {Seed ^ 17}, iteration {i}: north {north}, east {east}, courses {ownCog} / {tgtCog}, speeds {ownSog} / {tgtSog}");
        }
        await Assert.That(closing).IsGreaterThan(Iterations / 4);
    }

    private static double Norm360Deg(double d)
    {
        d %= 360;
        return d < 0 ? d + 360 : d;
    }

    [Test]
    public async Task Classify_CrossingFromStarboardAndPortAreReciprocal()
    {
        // When A sees B coming from starboard (give-way for A), B sees
        // A coming from port (stand-on for B). Pin this; a regression
        // that swapped the port/stbd labels would silently flip every
        // crossing duty across the chartplotter.
        var rng = new Random(Seed ^ 6);
        int matched = 0;
        for (int i = 0; i < Iterations; i++)
        {
            double cogA = rng.NextDouble() * Math.PI * 2.0;
            // Force perpendicular-ish encounter so we hit a crossing.
            double cogB = cogA + Math.PI * 0.5 + (rng.NextDouble() - 0.5) * 0.5;
            double sogA = 5.0 + rng.NextDouble() * 10.0;
            double sogB = 5.0 + rng.NextDouble() * 10.0;
            double latA = rng.NextDouble() * 1.0 - 0.5;
            double lonA = rng.NextDouble() * 1.0 - 0.5;
            double offset = 0.005 + rng.NextDouble() * 0.02;
            // Place B somewhere off A's beam.
            double bearingFromA = cogA + (rng.Next(2) == 0 ? Math.PI / 2 : -Math.PI / 2);
            double latB = latA + Math.Cos(bearingFromA) * offset;
            double lonB = lonA + Math.Sin(bearingFromA) * offset;

            var r1 = Colregs.Classify(latA, lonA, cogA, sogA, latB, lonB, cogB, sogB);
            var r2 = Colregs.Classify(latB, lonB, cogB, sogB, latA, lonA, cogA, sogA);

            if (r1.Category is not (Colregs.Category.CrossingFromStarboard or Colregs.Category.CrossingFromPort))
                continue;
            matched++;
            // Both have the other on the same side only once A is past B's
            // bow: close to it, and on the side it goes to.
            double aFromB = Norm360Deg((bearingFromA + Math.PI - cogB) * 180 / Math.PI);
            bool toStarboard = Math.Sin(cogA - cogB) > 0;
            bool pastTheBow = toStarboard ? aFromB < 22.5 : aFromB > 337.5;
            if (r2.Category == r1.Category && !pastTheBow)
                Assert.Fail($"seed {Seed ^ 6}, iteration {i}: {r1.Category} for both");
        }
        await Assert.That(matched).IsGreaterThan(20);
    }

    [Test]
    public async Task Classify_HeadOnIsSymmetric()
    {
        // Head-on is the one category where both vessels see the same
        // category from each side. (Rule 14 explicitly says BOTH turn
        // starboard.)
        var rng = new Random(Seed ^ 7);
        int matched = 0;
        for (int i = 0; i < Iterations; i++)
        {
            // Place B ahead of A; make B's heading reciprocal-ish.
            double cog = rng.NextDouble() * Math.PI * 2.0;
            double recip = Norm2Pi(cog + Math.PI + (rng.NextDouble() - 0.5) * 0.1);
            double sog = 5.0 + rng.NextDouble() * 10.0;
            double latA = rng.NextDouble() * 1.0 - 0.5;
            double lonA = rng.NextDouble() * 1.0 - 0.5;
            double offset = 0.005 + rng.NextDouble() * 0.02;
            double latB = latA + Math.Cos(cog) * offset;
            double lonB = lonA + Math.Sin(cog) * offset;

            var r1 = Colregs.Classify(latA, lonA, cog, sog, latB, lonB, recip, sog);
            var r2 = Colregs.Classify(latB, lonB, recip, sog, latA, lonA, cog, sog);

            if (r1.Category == Colregs.Category.HeadOn)
            {
                matched++;
                await Assert.That(r2.Category).IsEqualTo(Colregs.Category.HeadOn);
            }
        }
        await Assert.That(matched).IsGreaterThan(20);
    }

    private static double Norm2Pi(double r)
    {
        r %= Math.PI * 2.0;
        return r < 0 ? r + Math.PI * 2.0 : r;
    }
}
