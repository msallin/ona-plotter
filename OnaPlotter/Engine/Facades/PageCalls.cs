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
    public Task Run => Quiet();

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

/// <summary>
/// The page callbacks of a chart session that was given none
/// (<see cref="MapInitRequest.Callbacks"/> null): each callback logs once,
/// at Debug, and does nothing, so the GL chart moves, follows and turns
/// while nothing reaches a page.
/// </summary>
public sealed class UnwiredPageCallbacks(ILogger logger) : IMapPageCallbacks
{
    // The callbacks logged so far: a repeat adds nothing and allocates
    // nothing.
    private readonly HashSet<string> _noted = [];

    public void OnMapBoundsChanged(double west, double south, double east, double north, double centerLat,
        double centerLon, double zoom) => Note(nameof(OnMapBoundsChanged));

    public Task SetFollowFromJs(bool value) => Note(nameof(SetFollowFromJs));

    public Task OnMapContextMenu(double lat, double lon, double px, double py, double mapHeight, double metersPerPixel) =>
        Note(nameof(OnMapContextMenu));

    public void OnDismissContextMenu() => Note(nameof(OnDismissContextMenu));

    public Task OnKeyShortcut(string key) => Note(nameof(OnKeyShortcut));

    public void OnShowColregsHelp() => Note(nameof(OnShowColregsHelp));

    public Task OnToggleBuddy(string context, string? mmsi, string? name, bool currentlyBuddy) =>
        Note(nameof(OnToggleBuddy));

    public Task OnSnoozeVessel(string context, string? name) => Note(nameof(OnSnoozeVessel));

    public Task OnUnsnoozeVessel(string context, string? name) => Note(nameof(OnUnsnoozeVessel));

    public void OnPageHidden() => Note(nameof(OnPageHidden));

    public void OnPageVisible() => Note(nameof(OnPageVisible));

    public Task DeleteWaypoint(string id) => Note(nameof(DeleteWaypoint));

    public Task WaypointFocus(string id) => Note(nameof(WaypointFocus));

    public Task WaypointGoTo(string id) => Note(nameof(WaypointGoTo));

    public Task WaypointEdit(string id) => Note(nameof(WaypointEdit));

    public Task WaypointShare(string id) => Note(nameof(WaypointShare));

    public Task DeleteNote(string id) => Note(nameof(DeleteNote));

    public Task NoteGoTo(string id) => Note(nameof(NoteGoTo));

    public Task NoteEdit(string id) => Note(nameof(NoteEdit));

    public Task NoteShare(string id) => Note(nameof(NoteShare));

    public Task DeleteRegion(string id) => Note(nameof(DeleteRegion));

    public Task EditRegion(string id) => Note(nameof(EditRegion));

    public Task ActivateRouteById(string id) => Note(nameof(ActivateRouteById));

    public Task DeleteRouteById(string id) => Note(nameof(DeleteRouteById));

    public Task EditRouteById(string id) => Note(nameof(EditRouteById));

    public Task DeactivateActiveRoute() => Note(nameof(DeactivateActiveRoute));

    public Task JumpToRouteWaypoint(string routeId, int pointIndex) => Note(nameof(JumpToRouteWaypoint));

    private Task Note(string callback)
    {
        bool first;
        lock (_noted) first = _noted.Add(callback);
        if (first) logger.LogDebug("[map] {Callback}: the GL chart has no page callbacks", callback);
        return Task.CompletedTask;
    }
}
