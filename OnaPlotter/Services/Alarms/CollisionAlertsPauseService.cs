using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Pauses and resumes the server's Collision Alerts plugin alongside
/// Harbour mode, tells the helm when the plugin's pause changes under
/// them, and says why the plugin is quiet for the map's quiet chip.
/// <list type="bullet">
/// <item>Harbour mode on, with the plugin in use and active (then, or as
/// soon as it turns active while Harbour mode is on): PUT
/// <c>paused = 1</c>, once per Harbour mode session, so the plugin stops
/// alarming on every moored hull as the local CPA rule does. The pause
/// is the server's, so it silences the plugin on every display aboard.
/// A refused PUT leaves the plugin's alarms on and says so; one without
/// an answer may have paused them, so it counts as a pause to undo.</item>
/// <item>Harbour mode off: resume the plugin, but only a pause this
/// plotter set, or may have set, in this session. A pause found on startup (someone paused
/// it from another app, or Harbour mode was reset by a reload) is left
/// alone and stays visible through <see cref="Paused"/>.</item>
/// <item>The plugin resumes by itself when its pause runs out; while
/// Harbour mode is still on the helm is told (unless Harbour mode is about
/// to pause it itself because the pause that ran out was set
/// elsewhere).</item>
/// <item>Harbour mode off by any route (including the flow taking it
/// back after a failed chart update) undoes this plotter's pause, once.</item>
/// </list>
/// Safety: while the plugin is paused <see cref="ICollisionAlertSource.CoversTarget"/>
/// covers nothing, so the local CPA rule judges every boat (itself
/// suppressed while Harbour mode is on). Never throws into the UI.
/// </summary>
public sealed class CollisionAlertsPauseService
{
    internal const string PauseDeniedMessage =
        "Couldn't pause the server's collision alarms (login with write permission). They stay on.";
    internal const string PauseFailedMessage =
        "Couldn't pause the server's collision alarms (server error). They stay on.";
    internal const string PauseUnansweredMessage =
        "No answer to pausing the server's collision alarms. "
        + "They may be paused until Harbour mode is switched off.";
    internal const string ResumeDeniedMessage =
        "Couldn't resume the server's collision alarms (login with write permission). "
        + "They resume by themselves when the plugin's pause runs out.";
    internal const string ResumeFailedMessage =
        "Couldn't resume the server's collision alarms. "
        + "They resume by themselves when the plugin's pause runs out.";

    /// <summary>How a pause / resume PUT ended.</summary>
    private enum PutOutcome
    {
        Ok,
        /// <summary>401 / 403: the login may not write.</summary>
        Denied,
        /// <summary>The server answered with any other error.</summary>
        Failed,
        /// <summary>No answer: the server may have done it.</summary>
        Unanswered,
    }
    internal const string ResumedWhileHarborMessage =
        "Server collision alarms resumed; Harbour mode still hides moored targets.";

    private readonly ICollisionAlertSource _source;
    private readonly ICollisionAlertsApi _api;
    private readonly ISignalkClient _client;
    private readonly IAppSettings _settings;
    private readonly IToastService _toasts;
    private readonly ILogger<CollisionAlertsPauseService> _log;

    /// <summary>This plotter paused the plugin for Harbour mode, or may have
    /// (<see cref="PutOutcome.Unanswered"/>), and has not seen it resume
    /// since.</summary>
    private bool _pausedByHarbor;

    /// <summary>A pause was already tried in this Harbour mode session
    /// (whatever the outcome), so the plugin turning active later does not
    /// try again, and a pause that ran out is not renewed.</summary>
    private bool _harborPauseTried;
    private int? _lastPaused;

    /// <summary>The last flag any connection told: the plugin's pause may run
    /// out while the link is away.</summary>
    private int? _lastKnownPaused;
    private CollisionAlertsQuiet _lastShownQuiet;
    private bool _lastShownQuietStale;

    /// <summary>One PUT at a time, in the order the helm asked: a quick
    /// on/off must reach the server as pause then resume, and the off
    /// must see the outcome of the on.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CollisionAlertsPauseService(ICollisionAlertSource source, ICollisionAlertsApi api,
        ISignalkClient client, IAppSettings settings, IToastService toasts,
        ILogger<CollisionAlertsPauseService> log)
    {
        _source = source;
        _api = api;
        _client = client;
        _settings = settings;
        _toasts = toasts;
        _log = log;
        _lastPaused = _lastKnownPaused = client.Data.CollisionAlertsPaused;
        _lastShownQuiet = ShownQuiet;
        _lastShownQuietStale = ShownQuietIsStale;
        // Singleton for the app's lifetime, like the client: no unsubscribe.
        _client.OnDataChanged += Observe;
        _client.OnConnectionChanged += Observe;
        _settings.OnSettingsChanged += Observe;
    }

    /// <summary>Fires when <see cref="Paused"/>, <see cref="ShownQuiet"/> or
    /// <see cref="ShownQuietIsStale"/> changes. Raised on the delta receive path; subscribers marshal to
    /// their own context.</summary>
    public event Action? Changed;

    /// <summary>The plugin reports its alarms paused
    /// (<c>navigation.collisionAlerts.paused</c> = 1), whoever paused
    /// them.</summary>
    public bool Paused => _client.Data.CollisionAlertsPaused == 1;

    /// <summary>Why the plugin raises no alarms, for the map's quiet chip;
    /// <see cref="CollisionAlertsQuiet.None"/> when there is nothing to
    /// show: the plugin is alarming as usual (or isn't installed), the
    /// helm switched its use off in Settings, or the connection is down
    /// (what the plugin does then is unknown, and the connection chip
    /// says so). Plugin versions before 0.12.0 send no status heartbeat: only
    /// a pause is visible.</summary>
    public CollisionAlertsQuiet ShownQuiet
        => _source.Enabled && _client.IsConnected ? _source.Quiet : CollisionAlertsQuiet.None;

    /// <summary><see cref="ShownQuiet"/> is the last reason a status
    /// heartbeat reported, and that heartbeat is no longer fresh.</summary>
    public bool ShownQuietIsStale => ShownQuiet != CollisionAlertsQuiet.None && _source.QuietIsStale;

    /// <summary>Harbour mode just turned on or off on this plotter.</summary>
    public async Task HarborModeChangedAsync(bool on)
    {
        await _gate.WaitAsync();
        try
        {
            await ApplyHarborModeAsync(on);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ApplyHarborModeAsync(bool on)
    {
        if (on)
        {
            // A data or settings event since Harbour mode turned on may
            // already have triggered the pause (Observe); it is tried once.
            await TryPauseForHarborAsync();
            return;
        }
        await ResumeForHarborOffAsync();
    }

    /// <summary>Undoes this plotter's Harbour pause once Harbour mode is off,
    /// at most once: whichever of the flow's call and <see cref="Observe"/>
    /// gets here first sends it. Runs inside <see cref="_gate"/>.</summary>
    private async Task ResumeForHarborOffAsync()
    {
        if (_settings.HarborMode) return;
        // The next Harbour mode session may pause again.
        _harborPauseTried = false;
        if (!_pausedByHarbor) return;
        _pausedByHarbor = false;
        // Resume even when the flag already reads 0: a quick on/off can
        // beat the paused = 1 echo, and a second resume is harmless,
        // where a missed one leaves every app aboard without the
        // plugin's alarms until its pause runs out.
        var outcome = await PutAsync(paused: false);
        if (outcome != PutOutcome.Ok) _toasts.Warning(ResumeMessage(outcome));
    }

    /// <summary>Harbour mode is off but this plotter's pause stands: the
    /// flow took Harbour mode back (its chart update failed) after the
    /// pause had gone out, or never got to report the change.</summary>
    private async Task ResumeLateForHarborOffAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await ResumeForHarborOffAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Pauses the plugin for Harbour mode, at most once per Harbour
    /// mode session, and only a plugin that is in use and visibly at
    /// work: pausing one that is already quiet, or that this plotter
    /// ignores, would only change what other apps aboard show. Runs
    /// inside <see cref="_gate"/>.</summary>
    private async Task TryPauseForHarborAsync()
    {
        if (!_settings.HarborMode || _harborPauseTried) return;
        if (!_source.Enabled || _source.Presence != CollisionAlertsPresence.Active) return;
        _harborPauseTried = true;
        var outcome = await PutAsync(paused: true);
        _pausedByHarbor = outcome is PutOutcome.Ok or PutOutcome.Unanswered;
        // With Harbour mode off again the resume follows, and reports itself.
        bool isUndoneNext = outcome == PutOutcome.Unanswered && !_settings.HarborMode;
        if (outcome != PutOutcome.Ok && !isUndoneNext) _toasts.Warning(PauseMessage(outcome));
    }

    /// <summary>The plugin turned active while Harbour mode was already on
    /// (it was idle or not yet seen when Harbour mode started).</summary>
    private async Task PauseLateForHarborAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await TryPauseForHarborAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The helm asked to resume the plugin (quiet chip). Returns
    /// whether the server took it; a failure is toasted.</summary>
    public async Task<bool> ResumeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var outcome = await PutAsync(paused: false);
            if (outcome != PutOutcome.Ok) _toasts.Warning(ResumeMessage(outcome));
            return outcome == PutOutcome.Ok;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string PauseMessage(PutOutcome outcome) => outcome switch
    {
        PutOutcome.Denied => PauseDeniedMessage,
        PutOutcome.Unanswered => PauseUnansweredMessage,
        PutOutcome.Ok or PutOutcome.Failed => PauseFailedMessage,
    };

    private static string ResumeMessage(PutOutcome outcome)
        => outcome == PutOutcome.Denied ? ResumeDeniedMessage : ResumeFailedMessage;

    private async Task<PutOutcome> PutAsync(bool paused)
    {
        try
        {
            var result = await _api.SetPausedAsync(paused);
            if (result.Success) return PutOutcome.Ok;
            _log.LogWarning("Collision Alerts pause={Paused} not confirmed: {Status} {Error}",
                paused, result.StatusCode, result.Error);
            if (result.IsOutcomeUnknown) return PutOutcome.Unanswered;
            return result.StatusCode is 401 or 403 ? PutOutcome.Denied : PutOutcome.Failed;
        }
        catch (Exception ex)
        {
            // A UI action: whatever went wrong, the helm is told, never
            // Blazor's error UI. The request may have gone out.
            _log.LogWarning(ex, "Collision Alerts pause={Paused} failed", paused);
            return PutOutcome.Unanswered;
        }
    }

    private void Observe()
    {
        // Harbour mode is on and has not tried its pause yet: it will, as
        // soon as the plugin is active. Read before the pause below sets
        // the flag. Cheap flag checks first: Presence walks the AIS targets.
        bool harborPausePending = _settings.HarborMode && !_harborPauseTried && _source.Enabled;
        if (harborPausePending && _source.Presence == CollisionAlertsPresence.Active)
            _ = PauseLateForHarborAsync();
        else if (!_settings.HarborMode && _pausedByHarbor)
            _ = ResumeLateForHarborOffAsync();

        int? paused = _client.Data.CollisionAlertsPaused;
        var shown = ShownQuiet;
        bool stale = ShownQuietIsStale;
        if (paused == _lastPaused && shown == _lastShownQuiet && stale == _lastShownQuietStale) return;

        bool resumed = _lastKnownPaused == 1 && paused == 0;
        _lastPaused = paused;
        _lastKnownPaused = paused ?? _lastKnownPaused;
        _lastShownQuiet = shown;
        _lastShownQuietStale = stale;
        if (resumed)
        {
            _pausedByHarbor = false;
            // Not when Harbour mode is about to pause the plugin itself (a
            // pause set elsewhere ran out before this session tried one):
            // the alarms are not really back.
            if (_settings.HarborMode && !harborPausePending) _toasts.Info(ResumedWhileHarborMessage);
        }
        Changed?.Invoke();
    }
}
