using OnaPlotter.Engine.Layers;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Js;

/// <summary>
/// One counted boot (<see cref="IMapEngineSettings.MapEngineBootAttempts"/>).
/// It counts from before the engine starts, so a boot that kills the page is
/// counted, and it follows the page's visibility until <see cref="End"/>:
/// <list type="bullet">
/// <item>a page that is hidden does not count;</item>
/// <item>hiding or reloading it within <see cref="ForgiveTime"/> of its
/// being shown takes the attempt back, and showing it again counts it
/// again;</item>
/// <item>a page shown for longer than that keeps its attempt: the helm
/// saw a blank chart and left it.</item>
/// </list>
/// A reload hides the page first, so the browser reports both alike; a crash
/// reports nothing.
/// </summary>
public sealed class MapEngineBootAttempt(IMapEngineSettings settings, TimeProvider time, ILogger logger)
{
    /// <summary>How long a page has to be shown before leaving it counts as
    /// a failed boot.</summary>
    public static readonly TimeSpan ForgiveTime = TimeSpan.FromSeconds(5);

    /// <summary>Longest wait for the page's first visibility report; without
    /// one the page counts as shown.</summary>
    public static readonly TimeSpan FirstReportWait = TimeSpan.FromSeconds(3);

    /// <summary>The engine is being loaded: it is neither there yet nor
    /// known to have failed.</summary>
    public bool IsLoading => !_loaded && !_ended;

    private IDisposable? _watch;
    private bool _loaded;
    private bool _started;
    private bool _ended;
    private bool _hidden;
    private bool _counted;
    private long _shownAt;

    /// <summary>Counts the boot; false when the storage did not take it.
    /// Waits for the first report of <paramref name="visibility"/>: a page
    /// that goes away before it has started no engine.</summary>
    public async Task<bool> StartAsync(IPageVisibility? visibility)
    {
        if (visibility is not null)
        {
            var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _watch = visibility.Watch(hidden =>
            {
                OnHidden(hidden);
                reported.TrySetResult();
            });
            try { await reported.Task.WaitAsync(FirstReportWait, time); }
            catch (TimeoutException) { /* the page counts as shown */ }
        }
        // Left within the wait: nothing to count.
        if (_ended) return true;
        _shownAt = time.GetTimestamp();
        // Stored on a hidden page too: a storage that takes it once takes it
        // again when the page is shown.
        if (!await CountAsync())
        {
            End();
            return false;
        }
        _started = true;
        if (_hidden || _ended) await TakeBackAsync();
        return true;
    }

    /// <summary>Uncounts the boot if it is counted.</summary>
    public async Task TakeBackAsync()
    {
        if (!_counted) return;
        _counted = false;
        int attempts = settings.MapEngineBootAttempts;
        if (attempts > 0) await settings.SetMapEngineBootAttemptsAsync(attempts - 1);
    }

    /// <summary>The engine's module and GPU context are there.</summary>
    public void Loaded() => _loaded = true;

    /// <summary>The boot's outcome is known: the page's visibility changes
    /// nothing any more. Idempotent.</summary>
    public void End()
    {
        if (_ended) return;
        _ended = true;
        _watch?.Dispose();
    }

    private void OnHidden(bool hidden)
    {
        _hidden = hidden;
        if (!_started || _ended) return;
        if (!hidden)
        {
            _shownAt = time.GetTimestamp();
            if (!_counted) _ = QuietlyAsync(CountAsync());
        }
        else if (time.GetElapsedTime(_shownAt) < ForgiveTime) _ = QuietlyAsync(TakeBackAsync());
        else End();
    }

    private async Task<bool> CountAsync() =>
        _counted = await settings.SetMapEngineBootAttemptsAsync(settings.MapEngineBootAttempts + 1);

    private async Task QuietlyAsync(Task write)
    {
        try { await write; }
        catch (Exception ex) { logger.LogHandledError("[mapEngine] counting the boot failed", ex); }
    }
}
