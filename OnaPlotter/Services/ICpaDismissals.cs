namespace OnaPlotter.Services;

/// <summary>
/// Read side of the CPA alarms the helm dismissed, for the views that must
/// follow them (chart chip, vessel list) without depending on the whole
/// <see cref="IAlarmManager"/>.
/// </summary>
public interface ICpaDismissals
{
    /// <summary>Changes whenever a CPA dismissal starts, ends or moves, so
    /// a view that caches its output can tell it is stale.</summary>
    int DismissVersion { get; }

    /// <summary>True while a dismiss keeps a CPA alarm of the alarm level for
    /// <paramref name="targetKey"/> down, and none shows at that level. An
    /// emergency that was not dismissed as one is not held by it.</summary>
    bool IsCpaDismissed(string targetKey);
}
