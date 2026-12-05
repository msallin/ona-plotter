namespace OnaPlotter.Services;

/// <summary>
/// Read side of the helm's per-target alarm snoozes, for the views that
/// must follow them (chart chip, popup, vessel list) without depending on
/// the whole <see cref="IAlarmManager"/>. Keys are the alarm target keys:
/// the AIS vessel context (<c>vessels.urn:mrn:imo:mmsi:...</c>) for every
/// CPA source.
/// </summary>
public interface ISnoozeLedger
{
    /// <summary>Changes whenever a snooze is added, removed or expires, so
    /// a view that caches its output can tell it is stale.</summary>
    int SnoozeVersion { get; }

    /// <summary>When the snooze on <paramref name="targetKey"/> ends, or
    /// null when the target is not snoozed (or its snooze has expired).</summary>
    DateTime? SnoozedUntil(string targetKey);

    /// <summary>True while <paramref name="targetKey"/> is snoozed.</summary>
    bool IsSnoozed(string targetKey);
}
