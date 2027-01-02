using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// Whether an AIS vessel is moored. One instance serves the CPA judgement
/// and the Harbour-mode filter, so both see the same vessel moored from the
/// same moment.
/// </summary>
public interface IMooredVesselTracker
{
    /// <summary>True when the vessel counts as moored, by its
    /// <c>navigation.state</c> or, without one that says, by how long it has
    /// been slow.</summary>
    bool IsMoored(AisVessel v, DateTime now);

    /// <summary>Drops the state of vessels no longer in
    /// <paramref name="vessels"/>.</summary>
    void Cleanup(IReadOnlyCollection<AisVessel> vessels);
}
