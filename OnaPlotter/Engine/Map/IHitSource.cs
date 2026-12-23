namespace OnaPlotter.Engine.Map;

/// <summary>
/// A layer whose features can be hit: it offers each of them to the tester
/// (<see cref="HitTester.TestIcon"/>, <see cref="HitTester.TestPolyline"/>,
/// <see cref="HitTester.TestPolygon"/>) with a <see cref="HitTarget"/> it can
/// map back. The host runs every registered source for a query and reads the
/// winner; a source decides nothing about the others.
/// </summary>
public interface IHitSource
{
    /// <summary>Offers every feature that may be under
    /// <see cref="HitTester.Point"/>; reject by bounds first, so a query far
    /// from the source costs little. Allocation free.</summary>
    void Test(HitTester tester);
}
