using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary><see cref="RouteProgress.JoinIndex"/> on routes and positions at
/// random, measured against points on the legs.</summary>
public class RouteProgressFuzzTests
{
    private const int Iterations = 1500;

    // Deterministic seed so fuzz failures are reproducible.
    private const int FixedSeed = 0x12345;

    [Test]
    public async Task JoinIndex_EndsALegThatNoOtherIsClearlyNearerThan()
    {
        var rng = new Random(FixedSeed ^ 6);
        for (int i = 0; i < Iterations; i++)
        {
            // A few miles across: flat enough to measure the legs by points on them.
            var coords = new double[rng.Next(2, 12)][];
            for (int j = 0; j < coords.Length; j++) coords[j] = Somewhere();
            var boat = Somewhere();

            int join = RouteProgress.JoinIndex(coords, boat[0], boat[1]);

            await Assert.That(join).IsBetween(0, coords.Length - 1).Because($"iteration {i}, seed {FixedSeed ^ 6}");
            double nearest = Enumerable.Range(1, coords.Length - 1).Min(Meters);
            // The first waypoint ends no leg: it is ahead of the first one, or
            // the harbour of a round trip.
            double joined = join > 0 ? Meters(join) : Math.Min(Meters(1), Meters(coords.Length - 1));
            await Assert.That(joined).IsLessThan(nearest + 15).Because($"iteration {i}, seed {FixedSeed ^ 6}");

            double Meters(int leg)
            {
                double least = double.MaxValue;
                for (int k = 0; k <= 400; k++)
                {
                    double part = k / 400.0;
                    least = Math.Min(least, GeoMath.HaversineMeters(boat[0], boat[1],
                        coords[leg - 1][0] + part * (coords[leg][0] - coords[leg - 1][0]),
                        coords[leg - 1][1] + part * (coords[leg][1] - coords[leg - 1][1])));
                }
                return least;
            }
        }

        double[] Somewhere() => [54 + rng.NextDouble() * 0.05, 10 + rng.NextDouble() * 0.05];
    }
}
