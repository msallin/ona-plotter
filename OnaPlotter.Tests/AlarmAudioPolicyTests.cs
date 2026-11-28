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
    public async Task NothingSounding_Connected_Silent()
    {
        await Assert.That(AlarmAudioPolicy.CadenceMs(null, disconnected: false)).IsNull();
    }

    [Test]
    public async Task NothingSounding_Disconnected_DisconnectCadence()
    {
        await Assert.That(AlarmAudioPolicy.CadenceMs(null, disconnected: true))
            .IsEqualTo(AlarmAudioPolicy.DisconnectedCadenceMs);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DangerAlarm_DangerCadence_RegardlessOfConnection(bool disconnected)
    {
        // The case that used to break: a dropped link slowed a grounding
        // alarm to the 3 s cadence, and the reconnect silenced it.
        await Assert.That(AlarmAudioPolicy.CadenceMs(Alarm(AlarmSeverity.Danger), disconnected))
            .IsEqualTo(AlarmAudioPolicy.DangerCadenceMs);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WarnAlarm_WarnCadence_RegardlessOfConnection(bool disconnected)
    {
        await Assert.That(AlarmAudioPolicy.CadenceMs(Alarm(AlarmSeverity.Warn), disconnected))
            .IsEqualTo(AlarmAudioPolicy.WarnCadenceMs);
    }
}
