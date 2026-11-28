using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Decides what the single alarm speaker should play. Two sources want
/// it: the alarm stack (the highest-ranked audible alarm, from
/// <see cref="IAlarmManager.OnAlarmChanged"/>) and the lost-connection
/// warning. Deciding both in one place stops either source from
/// silencing the other: a reconnect must not quiet a sounding alarm,
/// an alarm clearing must not quiet the lost-connection warning, and a
/// dropped link must not slow a Danger alarm's cadence.
/// </summary>
public static class AlarmAudioPolicy
{
    /// <summary>Beep interval for a Danger alarm.</summary>
    public const int DangerCadenceMs = 1000;

    /// <summary>Beep interval for a Warn alarm.</summary>
    public const int WarnCadenceMs = 3000;

    /// <summary>Beep interval while the SignalK connection is lost and
    /// no alarm is sounding.</summary>
    public const int DisconnectedCadenceMs = 3000;

    /// <summary>The beep interval to play, or null for silence. A
    /// sounding alarm wins over the lost-connection warning because its
    /// cadence carries its severity.</summary>
    public static int? CadenceMs(AlarmInfo? sounding, bool disconnected) => sounding?.Severity switch
    {
        AlarmSeverity.Danger => DangerCadenceMs,
        AlarmSeverity.Warn => WarnCadenceMs,
        null => disconnected ? DisconnectedCadenceMs : null,
        _ => throw new ArgumentOutOfRangeException(nameof(sounding), "unhandled severity"),
    };
}
