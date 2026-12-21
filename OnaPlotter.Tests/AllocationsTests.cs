namespace OnaPlotter.Tests;

/// <summary>Pins the measuring helper the allocation-free tests rely on.</summary>
public class AllocationsTests
{
    private static object? _sink;

    [Test]
    public async Task MinOf_AllocationFreeAction_IsZero()
    {
        int counter = 0;
        Action count = () => counter++;
        await Assert.That(Allocations.MinOf(count, iterations: 100)).IsEqualTo(0L);
        await Assert.That(counter).IsGreaterThan(0);
    }

    [Test]
    public async Task MinOf_AllocatingAction_ReportsItInEveryRound()
    {
        // 100 arrays of 4 ints: at least 100 x 32 bytes, whatever the
        // object header size, so a real allocation can't hide in the min.
        Action allocate = () => _sink = new int[4];
        await Assert.That(Allocations.MinOf(allocate, iterations: 100, warmUp: 10, rounds: 3))
            .IsGreaterThanOrEqualTo(100L * 32);
    }

    [Test]
    public async Task MinOf_RejectsNonsense()
    {
        Action noop = () => { };
        await Assert.That(() => Allocations.MinOf(null!, 1)).Throws<ArgumentNullException>();
        await Assert.That(() => Allocations.MinOf(noop, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Allocations.MinOf(noop, 1, rounds: 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Allocations.MinOf(noop, 1, warmUp: -1)).Throws<ArgumentOutOfRangeException>();
    }
}
