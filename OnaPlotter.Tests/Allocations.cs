namespace OnaPlotter.Tests;

/// <summary>
/// Measures managed allocations of a hot path for allocation-free tests.
/// A single measurement is noisy: tiered JIT recompiles a method after
/// its first calls and the runtime can allocate on the measuring thread
/// while it does (a Release CI run saw 24 bytes on a path that allocates
/// nothing). So the path is warmed up first, then measured over several
/// rounds, and the smallest round counts: a real allocation shows in
/// every round, warm-up noise doesn't.
/// </summary>
public static class Allocations
{
    /// <summary>
    /// Bytes allocated on this thread by <paramref name="iterations"/>
    /// calls of <paramref name="action"/>, the minimum over
    /// <paramref name="rounds"/> rounds after <paramref name="warmUp"/>
    /// unmeasured calls. Build the delegate once, before the call: a
    /// lambda capturing locals allocates when it is created, not when it
    /// runs.
    /// </summary>
    public static long MinOf(Action action, int iterations, int warmUp = 500, int rounds = 5)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rounds, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(warmUp);

        for (int i = 0; i < warmUp; i++) action();

        long min = long.MaxValue;
        for (int r = 0; r < rounds; r++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++) action();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated < min) min = allocated;
        }
        return min;
    }
}
