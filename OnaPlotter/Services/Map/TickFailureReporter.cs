using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Runs the steps of the chart's per-tick update (about once a second), so
/// that one that fails keeps none of the others back: the boat goes on moving
/// while the active route cannot be drawn. A failing step is logged as a
/// handled error (browser console + SignalK server log) and tells the helm
/// with a "Chart update failed" toast, once per streak: its repeats stay quiet
/// until it succeeds, also when a tick that was held up and a later one
/// overlap.
/// Not thread-safe: use it from the renderer's dispatcher.
/// </summary>
public sealed class TickFailureReporter(ILogger logger, IToastService toasts)
{
    /// <summary>Toast text; stable so the toast service dedupes it.</summary>
    public const string ToastMessage = "Chart update failed";

    // One gate per step that fails.
    private readonly Dictionary<string, LogGate> _failing = [];

    /// <summary>Runs one step of a tick.</summary>
    /// <param name="step">What the step does, as the log names it.</param>
    /// <param name="work">The step.</param>
    public void Run(string step, Action work)
    {
        try
        {
            work();
            _failing.Recover(step);
        }
        catch (Exception ex) { Failed(step, ex); }
    }

    /// <summary>Runs one step that takes what it works on as
    /// <paramref name="state"/>, so a step run every tick can be a static
    /// lambda and costs no delegate or closure.</summary>
    /// <param name="step">What the step does, as the log names it.</param>
    /// <param name="state">Handed to <paramref name="work"/>.</param>
    /// <param name="work">The step.</param>
    public void Run<TState>(string step, TState state, Action<TState> work)
    {
        try
        {
            work(state);
            _failing.Recover(step);
        }
        catch (Exception ex) { Failed(step, ex); }
    }

    /// <inheritdoc cref="Run(string, Action)"/>
    public async Task RunAsync(string step, Func<Task> work)
    {
        try
        {
            await work();
            _failing.Recover(step);
        }
        catch (Exception ex) { Failed(step, ex); }
    }

    /// <inheritdoc cref="Run{TState}"/>
    public async Task RunAsync<TState>(string step, TState state, Func<TState, Task> work)
    {
        try
        {
            await work(state);
            _failing.Recover(step);
        }
        catch (Exception ex) { Failed(step, ex); }
    }

    private void Failed(string step, Exception ex)
    {
        // The page went away meanwhile.
        if (ex is ObjectDisposedException || !_failing.ShouldLog(step)) return;
        logger.LogHandledError($"[data tick] {step} failed", ex);
        toasts.Error(ToastMessage);
    }
}
