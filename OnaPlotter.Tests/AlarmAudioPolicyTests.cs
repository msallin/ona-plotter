using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// The one speaker serves both the alarm stack and the lost-connection
/// warning. Pins which wins in every combination.
/// </summary>
public class AlarmAudioPolicyTests
{
    private static AlarmInfo Alarm(AlarmSeverity sev) => new(AlarmRuleId.Shallow, "SHALLOW", "x", sev);

    [Test]
    [Arguments(null, false, null)]
    [Arguments(null, true, AlarmAudioPolicy.DisconnectedCadenceMs)]
    // A dropped link must not slow a grounding alarm to the 3 s cadence,
    // nor a reconnect silence it.
    [Arguments(AlarmSeverity.Danger, false, AlarmAudioPolicy.DangerCadenceMs)]
    [Arguments(AlarmSeverity.Danger, true, AlarmAudioPolicy.DangerCadenceMs)]
    [Arguments(AlarmSeverity.Warn, false, AlarmAudioPolicy.WarnCadenceMs)]
    [Arguments(AlarmSeverity.Warn, true, AlarmAudioPolicy.WarnCadenceMs)]
    public async Task TheAlarmSetsTheCadence_AndWithoutOneTheLostLink(
        AlarmSeverity? severity, bool disconnected, int? cadenceMs)
    {
        var alarm = severity is { } s ? Alarm(s) : null;

        await Assert.That(AlarmAudioPolicy.CadenceMs(alarm, disconnected)).IsEqualTo(cadenceMs);
    }
}
