namespace OnaPlotter.Models;

/// <summary>
/// Opaque handle representing the cross-plotter ack capability for a
/// single <see cref="AlarmInfo"/>. Returned by alarm sources that
/// originate from a synchronisable transport (currently SignalK v2
/// server notifications via <c>ServerNotificationsAlarmRule</c>);
/// invoked by <c>AlarmManager.DismissAsync</c> when the helm clears
/// the banner so the dismissal propagates to other plotters.
/// <para>
/// The point of the abstraction is to keep <see cref="AlarmInfo"/>
/// transport-neutral. Transport-specific fields on the record (a SignalK
/// v2 <c>NotificationId</c> + <c>CanAcknowledge</c>, say) would have to
/// duplicate or encode through as soon as a second transport appears
/// (NMEA-2000 PGN gateway, peer UDP feed, future SignalK v3). An opaque handle pushes that
/// complexity into the source-specific implementation, leaving the
/// alarm record clean.
/// </para>
/// <para>
/// Null on alarms produced by purely-local rules (SHALLOW, CPA, etc.
/// before <c>AlarmPublisher</c> raises them) and on every alarm when
/// the server is pre-2.21 (no v2 enrichment, nothing to ack remotely).
/// </para>
/// </summary>
public interface IAlarmAcknowledger
{
    /// <summary>True when the underlying transport will accept an ack
    /// for this alarm (SignalK v2: <c>status.canAcknowledge</c>). When
    /// false, local dismiss still clears the helm's own view, but
    /// nothing syncs to other plotters.</summary>
    bool CanAcknowledge { get; }

    /// <summary>True when the transport will accept a silence (audible
    /// off, banner stays; SignalK v2: <c>status.canSilence</c>). When
    /// false a mute still applies on this plotter but doesn't sync.
    /// Whether the helm may mute at all is
    /// <see cref="AlarmInfo.Muteable"/>.</summary>
    bool CanSilence { get; }

    /// <summary>Fire-and-forget remote acknowledge. Called by
    /// <c>AlarmManager.DismissAsync</c> after the local banner has
    /// already cleared. Implementations should swallow transport
    /// failures (network blip, server 5xx) silently or log via the
    /// shared error relay - the local dismiss already happened, and
    /// rolling the UI back on a flaky link is worse than a silent
    /// failure to propagate.</summary>
    Task AcknowledgeAsync();

    /// <summary>Fire-and-forget remote silence. Called by
    /// <c>AlarmManager.SilenceAsync</c> after the local banner has
    /// already gone quiet; same failure contract as
    /// <see cref="AcknowledgeAsync"/>.</summary>
    Task SilenceAsync();
}
