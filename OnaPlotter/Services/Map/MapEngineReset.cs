using Microsoft.Extensions.Logging;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// One step of the Map page's engine reset, in the order
/// <see cref="MapEngineReset.Order"/> runs them.
/// </summary>
public enum MapEngineResetStep
{
    /// <summary>Every active MOB pin, before anything else.</summary>
    Distress,
    /// <summary>A full AIS snapshot: the distress beacons (SART, MOB,
    /// EPIRB) and the CPA bands, right after the MOB pins.</summary>
    Ais,
    /// <summary><see cref="MapControlStateReplay"/>: the global state no
    /// setting holds, which the later pushes assume (night palette,
    /// orientation, harbor mode).</summary>
    ControlState,
    /// <summary><see cref="MapDisplaySettingsController.PushAllAsync"/>:
    /// every display value Settings holds.</summary>
    DisplaySettings,
    /// <summary>The own-ship frame: the page's frame caches forgotten and a
    /// frame sent at once.</summary>
    OwnShip,
    /// <summary>Saved routes, an edited active route hidden again, then the
    /// active route.</summary>
    Routes,
    /// <summary>The other waypoints, notes, regions and the circle
    /// preview.</summary>
    Resources,
    /// <summary>AtoNs and marine POIs.</summary>
    Marks,
    /// <summary>The weather overlay and the server track.</summary>
    Overlays,
    /// <summary>The charts, last: their reset settles only once every
    /// layer's loop is back in line.</summary>
    Charts,
}

/// <summary>
/// What the Map page does for each <see cref="MapEngineResetStep"/>: the
/// page owns the controllers and the lists they draw from, so it
/// implements the steps; <see cref="MapEngineReset"/> owns their order.
/// Each step re-pushes its slice whatever was pushed before (every step is
/// idempotent) and does nothing while its controller does not exist yet.
/// </summary>
public interface IMapEngineResetSteps
{
    Task RunAsync(MapEngineResetStep step);
}

/// <summary>What <see cref="MapEngineReset.RequestReinit"/> did.</summary>
public enum MapEngineReinitOutcome
{
    /// <summary>The engine is rebuilding: a context loss and restore follow,
    /// and the restore runs the reset.</summary>
    Started,
    /// <summary>An edit is in progress; it runs once the edit ends
    /// (<see cref="MapEngineReset.PollDeferred"/>).</summary>
    Deferred,
    /// <summary>The context is already lost (its restore resets
    /// everything), or the reset was disposed.</summary>
    Ignored,
    /// <summary>The engine cannot rebuild itself (no
    /// <c>WEBGL_lose_context</c>, Leaflet).</summary>
    Unavailable,
    /// <summary>The link is down: the tiles stalled for want of a network,
    /// which a rebuild cannot bring back.</summary>
    Offline,
    /// <summary>A reinit ran less than <see cref="MapEngineReset.ReinitCooldown"/>
    /// ago: a stall that comes back after one is not the engine's.</summary>
    CoolingDown,
}

/// <summary>
/// The Map page's engine reset protocol (contract §9.1): the GPU
/// context state the page shows, and the re-push of everything the page
/// put on the chart when the engine comes back.
/// <para>The engine's layers keep their state through a loss and redraw it
/// themselves (contract §9). The re-push lands on that state and changes
/// nothing but the MOB pins, re-added; what would start a layer over (the
/// anchor watch and its swing trail, the radar's sockets, the local trail)
/// has no step.</para>
/// <list type="bullet">
/// <item><description><see cref="OnContextLost"/>: <see cref="ContextLost"/>
/// turns true (the page shows the relative plot) and a deferred reinit is
/// dropped, since the restore resets anyway.</description></item>
/// <item><description><see cref="OnContextRestoredAsync"/>: the fallback
/// hides at once; the re-push runs after a yield, so the page renders the
/// chart back before it, and outside the engine's restore callback. Every
/// slice goes in <see cref="Order"/>: distress first (MOB pins, then the
/// AIS beacons), then the control state the later pushes assume, then the
/// rest by how much the helm's safety rests on it, the charts last. Never
/// deferred: the context was really lost.</description></item>
/// <item><description><see cref="RequestReinit"/>: a reinit the page asks
/// for (a tile stall) only while the link is up and once per
/// <see cref="ReinitCooldown"/>; it waits while an edit is in progress
/// (<see cref="IEditSessionState"/>), so it never throws away half-finished
/// work, and <see cref="PollDeferred"/> runs it once the edit ends.</description></item>
/// </list>
/// <para>A reset requested while one runs is coalesced: the MOB pins go
/// again at once, beside the running step, and the running pass starts
/// over from distress at its next step boundary; the last pass, which runs
/// to the end, sees the latest state. A pass stops at a step boundary when
/// the context is lost again (its restore runs another). A step that throws
/// is logged (once until it next succeeds) and the next step still runs: a
/// failed weather push must never keep the AIS picture off the chart.</para>
/// <para>Single-threaded, like the page: every call comes through the
/// page's renderer dispatcher.</para>
/// </summary>
public sealed class MapEngineReset : IDisposable
{
    /// <summary>The least time between two reinits.</summary>
    public static readonly TimeSpan ReinitCooldown = TimeSpan.FromMinutes(5);

    private static readonly MapEngineResetStep[] Steps = Enum.GetValues<MapEngineResetStep>();

    private readonly IMapEngineResetSteps _steps;
    private readonly IEditSessionState _edits;
    private readonly Func<bool> _reinit;
    private readonly Func<bool> _linkUp;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    // One gate per step: a step failing on every reset logs once.
    private readonly LogGate[] _failures = new LogGate[Steps.Length];
    private Task? _running;
    private bool _again;
    private bool _disposed;
    private long? _lastReinitTimestamp;

    /// <param name="steps">The page's steps.</param>
    /// <param name="edits">Whether an edit is in progress.</param>
    /// <param name="reinit">Asks the engine to rebuild itself; false when
    /// it cannot.</param>
    /// <param name="linkUp">Whether the network is up (the Signal K
    /// connection).</param>
    /// <param name="time">The reinit cooldown's clock.</param>
    /// <param name="logger">Step failures.</param>
    public MapEngineReset(IMapEngineResetSteps steps, IEditSessionState edits, Func<bool> reinit,
        Func<bool> linkUp, TimeProvider time, ILogger logger)
    {
        _steps = steps ?? throw new ArgumentNullException(nameof(steps));
        _edits = edits ?? throw new ArgumentNullException(nameof(edits));
        _reinit = reinit ?? throw new ArgumentNullException(nameof(reinit));
        _linkUp = linkUp ?? throw new ArgumentNullException(nameof(linkUp));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The order a reset runs its steps in: every
    /// <see cref="MapEngineResetStep"/>, in declaration order.</summary>
    public static ReadOnlySpan<MapEngineResetStep> Order => Steps;

    /// <summary>True from a context loss to its restore: the page shows the
    /// relative plot instead of the chart.</summary>
    public bool ContextLost { get; private set; }

    /// <summary>A reinit waits for an edit to end.</summary>
    public bool ReinitPending { get; private set; }

    /// <summary>True while a reset runs.</summary>
    public bool IsRunning => _running is { IsCompleted: false };

    /// <summary>The engine lost its GPU context.</summary>
    public void OnContextLost()
    {
        if (_disposed) return;
        ContextLost = true;
        ReinitPending = false;
    }

    /// <summary>The engine has its context back: <see cref="ContextLost"/>
    /// turns false before the first await, then everything is re-pushed
    /// after a yield. The task completes once the reset (and any coalesced
    /// one) ends.</summary>
    public async Task OnContextRestoredAsync()
    {
        if (_disposed) return;
        ContextLost = false;
        await Task.Yield();
        await RunAsync();
    }

    /// <summary>
    /// Runs every step in <see cref="Order"/>, or, while a reset runs,
    /// re-pushes the MOB pins at once, marks the pass to start over and
    /// returns its task. Never throws; a no-op once disposed.
    /// </summary>
    public Task RunAsync()
    {
        if (_disposed) return Task.CompletedTask;
        if (_running is { IsCompleted: false } running)
        {
            _again = true;
            // Distress can't wait for a long step (a chart loop's retries):
            // it is idempotent, so it goes now.
            _ = RunStepAsync(MapEngineResetStep.Distress);
            return running;
        }
        _running = LoopAsync();
        return _running;
    }

    /// <summary>
    /// Asks the engine to rebuild itself (the page's answer to a tile
    /// stall): only while the link is up and once per
    /// <see cref="ReinitCooldown"/>; deferred while an edit is in progress;
    /// ignored while the context is lost, whose restore resets anyway.
    /// </summary>
    public MapEngineReinitOutcome RequestReinit()
    {
        if (_disposed || ContextLost) return MapEngineReinitOutcome.Ignored;
        if (!_linkUp())
        {
            ReinitPending = false;
            return MapEngineReinitOutcome.Offline;
        }
        if (_lastReinitTimestamp is long last && _time.GetElapsedTime(last) < ReinitCooldown)
        {
            ReinitPending = false;
            return MapEngineReinitOutcome.CoolingDown;
        }
        if (_edits.IsActive)
        {
            ReinitPending = true;
            return MapEngineReinitOutcome.Deferred;
        }
        ReinitPending = false;
        if (!_reinit()) return MapEngineReinitOutcome.Unavailable;
        _lastReinitTimestamp = _time.GetTimestamp();
        return MapEngineReinitOutcome.Started;
    }

    /// <summary>Runs a deferred reinit once no edit is in progress. Cheap
    /// enough for every render and tick: a flag check while none is
    /// pending.</summary>
    public MapEngineReinitOutcome? PollDeferred()
    {
        if (!ReinitPending || _edits.IsActive) return null;
        return RequestReinit();
    }

    public void Dispose()
    {
        _disposed = true;
        ReinitPending = false;
    }

    private async Task LoopAsync()
    {
        do
        {
            _again = false;
            foreach (var step in Steps)
            {
                // Disposed, a newer reset came in (start over from distress
                // rather than finish pushing to the engine that went), or
                // lost again (its restore runs a new pass).
                if (_disposed || _again || ContextLost) break;
                await RunStepAsync(step);
            }
        }
        while (_again && !_disposed && !ContextLost);
    }

    private async Task RunStepAsync(MapEngineResetStep step)
    {
        try
        {
            await _steps.RunAsync(step);
            _failures[(int)step].Recover();
        }
        catch (Exception ex)
        {
            if (_failures[(int)step].ShouldLog())
                _logger.LogWarning(ex, "[map] engine reset: the {Step} step failed; the rest still runs", step);
        }
    }
}
