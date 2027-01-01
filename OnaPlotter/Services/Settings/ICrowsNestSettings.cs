using OnaPlotter.Models;

namespace OnaPlotter.Services.Settings;

/// <summary>The types of Crow's Nest points the helm ticked (Layers > Crow's
/// Nest), none at first; each under <c>crowsNest.{type}.v1</c>.</summary>
public interface ICrowsNestSettings
{
    /// <summary>Replaced at a change and kept otherwise: compare
    /// references.</summary>
    IReadOnlySet<CrowsNestType> EnabledCrowsNest { get; }

    Task SetCrowsNestAsync(CrowsNestType type, bool enabled);
}
