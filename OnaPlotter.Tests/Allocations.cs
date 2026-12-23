namespace OnaPlotter.Tests;

/// <summary>
/// Measures the managed bytes a hot-path call allocates on this thread.
/// A single measurement is noisy: tiered JIT recompiles a method after
/// its first calls and the runtime can allocate on the measuring thread
/// while it does (a Release CI run saw 24 bytes on a path that allocates
/// nothing). So <see cref="MinOf"/> warms the path up first, then measures
/// it over several rounds, and the smallest round counts: a real
/// allocation shows in every round, warm-up noise doesn't.
/// <see cref="In"/> measures one stretch the test set up itself. The
/// delegate is created by the caller before the measurement (a lambda
/// capturing locals allocates when it is created, not when it runs), and
/// invoking it allocates nothing.
/// </summary>
public static class Allocations
{
    /// <summary>
    /// The bytes one run of <paramref name="action"/> allocates, with no
    /// warm-up and no repeat: for a measured stretch that changes state as
    /// it goes (fill a cache, run a script of gestures), set up and warmed
    /// by the test itself. Prefer <see cref="MinOf"/> wherever the action
    /// can run again.
    /// </summary>
    public static long In(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>
    /// The fewest bytes one round of <paramref name="iterations"/> calls of
    /// <paramref name="action"/> allocated, over <paramref name="rounds"/>
    /// rounds after <paramref name="warmUp"/> unmeasured calls. A short
    /// warm-up leaves tiered recompilation (and a first JIT of a rarely
    /// taken path) to land inside a measured round, which then reads a few
    /// KB for code that allocates nothing; a real per-call allocation shows
    /// in every round, so the minimum keeps it and drops the one-off.
    /// Assert it is 0.
    /// </summary>
    public static long MinOf(Action action, int iterations = 1, int warmUp = 300, int rounds = 5)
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
