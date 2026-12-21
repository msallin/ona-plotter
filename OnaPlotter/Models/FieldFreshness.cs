namespace OnaPlotter.Models;

/// <summary>
/// Freshness category of the depth card
/// (<see cref="NavigationData.DepthFreshness"/>), from the depth
/// channels' state (<see cref="InstrumentReadings"/>). The card renders
/// the category rather than reimplementing the thresholds.
/// </summary>
public enum FieldFreshness
{
    /// <summary>Never received. The card renders "--", no chip.</summary>
    Missing,

    /// <summary>Live (younger than <see cref="InstrumentFreshness.DepthStaleAfter"/>).
    /// Render as normal.</summary>
    Live,

    /// <summary>Not live but not yet lost: the value reads "--" with the
    /// "No live depth" chip; SHALLOW still rides the gap on the last
    /// known depth.</summary>
    Stale,

    /// <summary>Every published depth is lost
    /// (<see cref="InstrumentFreshness.LostAfter"/>): the "Depth lost"
    /// chip, and DEPTH LOST in the alarm banner while SHALLOW is armed.</summary>
    Dead,
}
