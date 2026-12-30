using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Sounds the alarms: keeps the beep of <c>audioAlert.js</c> at what
/// <see cref="AlarmAudioPolicy"/> wants for the alarm that sounds
/// (<see cref="IAlarmManager.OnAlarmChanged"/>) and for a lost connection.
/// <para>Built before the first evaluation (<see cref="Startup.SafetyBootstrap"/>),
/// so that it hears of every alarm, whatever page is up. Nothing sounds before
/// <see cref="LoadAsync"/>.</para>
/// </summary>
public sealed class AlarmSounder
{
    private readonly ISignalkClient _signalk;
    private readonly IToastService _toasts;
    private readonly ILogger<AlarmSounder> _logger;
    private readonly JsModule _player;

    private AlarmInfo? _sounding;
    // Set at an edge only: a boot that is not connected yet is no loss.
    private bool _isLinkLost;
    // What the player was last told, null for silence.
    private int? _playingMs;

    public AlarmSounder(IJSRuntime js, IAlarmManager alarms, ISignalkClient signalk, IToastService toasts,
        ILogger<AlarmSounder> logger)
    {
        _signalk = signalk;
        _toasts = toasts;
        _logger = logger;
        _player = new JsModule(js, "./js/platform/audioAlert.js");
        alarms.OnAlarmChanged += HandleAlarmChanged;
        signalk.OnConnectionChanged += HandleConnectionChanged;
    }

    /// <summary>Loads the player and starts what should be sounding by now. A
    /// failure pins a card that offers another try, as the app goes on without
    /// a sound.</summary>
    /// <exception cref="JSDisconnectedException">The page is leaving.</exception>
    public async Task LoadAsync()
    {
        try
        {
            await _player.GetAsync();
            await PlayAsync(rearm: true);
        }
        catch (JSException ex)
        {
            _logger.LogHandledError("[alarm] no alarm sound", ex);
            _toasts.PinnedAction("Alarm sound unavailable", "Retry", LoadAsync, ToastLevel.Error);
        }
    }

    // The alarm of the event, not the one that stands by the time the player
    // answers. Each new one is heard at once, also at an unchanged interval.
    private void HandleAlarmChanged(AlarmInfo? sounding)
    {
        _sounding = sounding;
        _ = FollowAsync(rearm: sounding is not null);
    }

    private void HandleConnectionChanged()
    {
        if (_isLinkLost == !_signalk.IsConnected) return;
        _isLinkLost = !_isLinkLost;
        _ = FollowAsync(rearm: false);
    }

    private async Task FollowAsync(bool rearm)
    {
        try { await PlayAsync(rearm); }
        catch (Exception ex) { _logger.LogHandledError("[alarm] the sound did not follow the alarms", ex); }
    }

    /// <summary>Brings the player in line. A start replays the first beep, so it
    /// is told only of another interval, or when <paramref name="rearm"/>
    /// asks.</summary>
    private async Task PlayAsync(bool rearm)
    {
        if (_player.Loaded is not { } player) return;
        int? wantedMs = AlarmAudioPolicy.CadenceMs(_sounding, _isLinkLost);
        if (wantedMs == _playingMs && !(rearm && wantedMs is not null)) return;
        // Noted before the call: a change made while it runs is sent too.
        _playingMs = wantedMs;
        if (wantedMs is { } ms) await player.InvokeVoidQuietAsync("startAlarm", ms);
        else await player.InvokeVoidQuietAsync("stopAlarm");
    }
}
