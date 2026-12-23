using Microsoft.Extensions.Logging;

namespace OnaPlotter.Services;

/// <summary>
/// Runs the saves of one Save button, one at a time: a double tap would store
/// two. A save that is not through after <see cref="Limit"/> is given up, or
/// before that by the helm (<see cref="GiveUp"/>), so that a request or a JS
/// call that hangs does not keep the button from the helm: its token is
/// cancelled, and it must write nothing from then on.
/// </summary>
/// <param name="time">The clock.</param>
/// <param name="logger">Gets what goes wrong after a save was given up.</param>
/// <param name="givenUp">Tells the helm that a save was given up.</param>
/// <param name="changed">Called when <see cref="InFlight"/> turned false or
/// <see cref="IsSlow"/> true.</param>
public sealed class SaveGuard(TimeProvider time, ILogger logger, Action givenUp, Action changed)
{
    /// <summary>How long a save may take. On a boat's network it takes about a
    /// second.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>After how long the helm is offered to stop waiting. Not at
    /// once: a tap meant for the open edit would leave it unknown whether a
    /// save that is about to get through did.</summary>
    public static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(5);

    // Of the save under way.
    private CancellationTokenSource? _limit;

    /// <summary>Whether a save is under way: the button is off.</summary>
    public bool InFlight { get; private set; }

    /// <summary>Whether the save under way takes longer than
    /// <see cref="SlowAfter"/>.</summary>
    public bool IsSlow { get; private set; }

    /// <summary>Gives the save under way up now, as <see cref="Limit"/> would:
    /// it does not take back what was sent.</summary>
    public void GiveUp()
    {
        if (InFlight) _limit?.Cancel();
    }

    /// <summary>Runs <paramref name="save"/>, unless one is under way.</summary>
    public async Task RunAsync(Func<CancellationToken, Task> save)
    {
        if (InFlight) return;
        InFlight = true;
        using var limit = _limit = new CancellationTokenSource(Limit, time);
        using var slow = time.CreateTimer(_ =>
        {
            if (!InFlight || _limit != limit) return;
            IsSlow = true;
            changed();
        }, null, SlowAfter, Timeout.InfiniteTimeSpan);
        Task? running = null;
        try
        {
            running = save(limit.Token);
            await running.WaitAsync(limit.Token);
            // It saw the limit and ended by itself.
            if (limit.IsCancellationRequested) givenUp();
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            givenUp();
        }
        finally
        {
            InFlight = IsSlow = false;
            changed();
        }
        // Until it is through, its token has to live.
        try { if (running is not null) await running; }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (limit.IsCancellationRequested) { logger.LogHandledError("[save] a given-up save failed", ex); }
    }
}
