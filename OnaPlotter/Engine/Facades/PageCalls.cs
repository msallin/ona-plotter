using Microsoft.Extensions.Logging;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// Calls into the chart page (<see cref="IMapPageCallbacks"/>) from the
/// engine: each runs after the frame or the event that raised it, never
/// inside the renderer's call, and one that throws is logged rather than
/// thrown into the frame. After <see cref="Close"/> (the layer's teardown)
/// nothing reaches the page. Callbacks come on a settle, a gesture or a
/// key, never per frame.
/// <para><b>Order.</b> Calls start in the order they were posted (a follow
/// change before the key that caused it, a menu before the next), but none
/// waits for an earlier one to finish, as the Leaflet chart's
/// <c>invokeMethodAsync</c> calls do not: a page call that awaits the
/// network (a MOB raise) holds back no bounds report, menu or key. One pump
/// after the frame starts everything posted since.</para>
/// </summary>
public sealed class PageCalls
{
    private readonly IMapPageCallbacks _page;
    private readonly ILogger _logger;
    // Guarded by itself: posts come from the frame, the pump runs after it
    // (one thread in the browser; the tests' thread pool is the reason).
    private readonly Queue<(Func<IMapPageCallbacks, Task> Call, string What)> _queue = new();
    private bool _pumping;
    private Task _running = Task.CompletedTask;
    private bool _closed;

    public PageCalls(IMapPageCallbacks page, ILogger logger)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Completes when every call posted so far has run, those it
    /// started included. For the tests, which await it instead of polling;
    /// nothing in the app reads it.</summary>
    internal Task Run => Quiet();

    /// <summary>Posts <paramref name="call"/> with <paramref name="arg"/>;
    /// <paramref name="what"/> names it in a failure's log line.</summary>
    public void Post<TArg>(Func<IMapPageCallbacks, TArg, Task> call, TArg arg, string what)
    {
        if (_closed) return;
        lock (_queue)
        {
            _queue.Enqueue((page => call(page, arg), what));
            if (_pumping) return;
            _pumping = true;
            Track(Pump());
        }
    }

    /// <summary>Nothing more reaches the page, also what is posted already.
    /// Idempotent.</summary>
    public void Close() => _closed = true;

    // After the frame: starts every queued call in order, none awaiting
    // another.
    private async Task Pump()
    {
        await Task.Yield();
        while (true)
        {
            (Func<IMapPageCallbacks, Task> Call, string What) next;
            lock (_queue)
            {
                if (!_queue.TryDequeue(out next))
                {
                    _pumping = false;
                    return;
                }
            }
            if (!_closed) Track(Guarded(next.Call, next.What));
        }
    }

    private async Task Guarded(Func<IMapPageCallbacks, Task> call, string what)
    {
        try { await call(_page); }
        // The page going away (as the Leaflet chart's .catch(() => {})).
        catch (ObjectDisposedException) { }
        catch (Microsoft.JSInterop.JSDisconnectedException) { }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogHandledError($"[map] the page's {what} failed", ex); }
    }

    private void Track(Task task)
    {
        lock (_queue) _running = _running.IsCompleted ? task : Task.WhenAll(_running, task);
    }

    private async Task Quiet()
    {
        // Until nothing was started while the last batch ran.
        while (true)
        {
            Task running;
            lock (_queue) running = _running;
            await running;
            lock (_queue)
            {
                if (ReferenceEquals(running, _running) && !_pumping) return;
            }
        }
    }
}
