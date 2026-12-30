namespace OnaPlotter.Services.Mob;

/// <summary>
/// The pace at which the MOB services repeat what the server did not take:
/// at once, then ever slower, and at once again when the link comes up
/// (<see cref="Now"/>). It never gives up.
/// </summary>
internal sealed class MobRetry(TimeProvider time, ILogger logger)
{
    /// <summary>What the helm reads when the server refuses without saying
    /// why. One that did not answer has a reason.</summary>
    public const string NoReason = "the server gave no reason";

    /// <summary>The waits between the attempts. The last one repeats for
    /// ever.</summary>
    private static readonly TimeSpan[] Waits =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];

    /// <summary>Completed, and replaced, to end every wait.</summary>
    private TaskCompletionSource _now = new();

    /// <summary>Whatever waits is tried now, and from there at the first
    /// pace again.</summary>
    public void Now()
    {
        var waiting = _now;
        _now = new TaskCompletionSource();
        waiting.SetResult();
    }

    /// <summary>Calls <paramref name="attempt"/>, with its number, until it
    /// returns true or <paramref name="ct"/> is cancelled. One that throws
    /// has failed. The first one runs before this returns, unless
    /// <paramref name="waitFirst"/>. Never throws.</summary>
    /// <param name="what">Names the work in the log.</param>
    public async Task RunAsync(string what, Func<int, Task<bool>> attempt, CancellationToken ct, bool waitFirst = false)
    {
        // Taken before each attempt, so a link that comes up while that one
        // is failing counts too.
        var now = _now.Task;
        for (int failed = waitFirst ? 1 : 0; ; failed++)
        {
            if (failed > 0)
            {
                await now.WaitAsync(Waits[Math.Min(failed, Waits.Length) - 1], time, ct)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (now.IsCompleted) failed = 0;
            }
            if (ct.IsCancellationRequested) return;
            now = _now.Task;
            try
            {
                if (await attempt(failed + 1).ConfigureAwait(false)) return;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                logger.LogError(ex, "[mob] {What} failed unexpectedly (attempt {Attempt})", what, failed + 1);
            }
        }
    }
}
