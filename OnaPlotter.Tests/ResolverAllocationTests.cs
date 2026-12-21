using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The icon and COG resolvers run on every frame and every HUD render:
/// their fallback chains are built once, so resolving allocates nothing,
/// down every step of the chain (each source picked, fields missing).
/// </summary>
public class ResolverAllocationTests
{
    [Test]
    public async Task Resolvers_AllocateNothing_DownTheWholeChain()
    {
        // Only a magnetic COG and a variation: every chain walks to its end.
        var nav = new NavigationData();
        nav.Apply("navigation.courseOverGroundMagnetic", 1.0);
        nav.Apply("navigation.magneticVariation", 0.05);
        var icons = Enum.GetValues<ShipOrientationSource>();
        var cogs = Enum.GetValues<CogSource>();
        double sink = 0;
        Action step = () =>
        {
            foreach (var s in icons)
                sink += ShipOrientationResolver.ResolveTrue(s, nav, 0.9, null) ?? 0;
            foreach (var s in cogs)
            {
                sink += CogSourceResolver.ResolveTrue(s, nav, null, 1.1) ?? 0;
                sink += CogSourceResolver.ResolveReading(s, nav, null, null)?.Rad ?? 0;
            }
        };

        await Assert.That(Allocations.MinOf(step, iterations: 1000)).IsEqualTo(0L);
        await Assert.That(sink).IsNotEqualTo(0.0);
    }
}
