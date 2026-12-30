namespace OnaPlotter.Services.Startup;

/// <summary>
/// Repeats work in the background at a pace of its own, for as long as its
/// connection lasts. A pass that throws is logged and costs only itself.
/// </summary>
internal static class BackgroundLoop
{
    /// <summary>Calls <paramref name="pass"/> until it returns true, which says
    /// that nothing is left to do, or <paramref name="ct"/> is cancelled. Never
    /// throws.</summary>
    /// <param name="pass">Runs up to its first await before this
    /// returns.</param>
    /// <param name="wait">The time from here to the next pass, asked for after
    /// each.</param>
    /// <param name="time">The clock of the waits.</param>
    /// <param name="logger">Hears of what a pass throws.</param>
    /// <param name="description">Names the work in the log.</param>
    /// <param name="ct">Its cancel is no fault and is not logged.</param>
    /// <param name="waitFirst">Whether the first pass comes after a wait
    /// too.</param>
    public static async Task RunAsync(Func<CancellationToken, Task<bool>> pass, Func<TimeSpan> wait,
        TimeProvider time, ILogger logger, string description, CancellationToken ct, bool waitFirst = false)
    {
        if (waitFirst) await WaitAsync();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await pass(ct)) return;
            }
            // Also a cancel that is not ours.
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                logger.LogWarning(ex, "Background loop '{Task}' failed, trying again in {Wait}", description, wait());
            }
            await WaitAsync();
        }

        async Task WaitAsync() => await Task.Delay(wait(), time, ct)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }
}
