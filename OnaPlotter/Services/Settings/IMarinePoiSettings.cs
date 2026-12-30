using OnaPlotter.Models;

namespace OnaPlotter.Services.Settings;

/// <summary>
/// Narrow surface for the OSM marine-POI overlay (Layers > Marine
/// services). Carved from <see cref="OnaPlotter.Services.IAppSettings"/>
/// per the same ISP pattern as <see cref="IMapDisplaySettings"/>.
///
/// <para>No category is enabled at first, so a fresh helm doesn't
/// see Overpass round-trips happening on first chart load. The helm
/// opts in per-category from the Layers panel.</para>
///
/// <para>Each persisted key sits under <c>marinePoi.{category}.v1</c>
/// in the KV store; bump to v2 if the meaning of "enabled" ever
/// changes (e.g. tri-state add / future cluster-marker preference).</para>
/// </summary>
public interface IMarinePoiSettings
{
    /// <summary>The categories the helm ticked. The set is replaced at a
    /// change and never changed in place: one who keeps it sees a change
    /// by comparing references.</summary>
    IReadOnlySet<MarinePoiCategory> EnabledMarinePois { get; }

    Task SetMarinePoiAsync(MarinePoiCategory category, bool enabled);
}
