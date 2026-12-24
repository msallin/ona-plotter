using OnaPlotter.Services.Map;

namespace OnaPlotter.Services.Js;

/// <summary>
/// The chart's marine-POI surface: the snapshot push and the master
/// visibility toggle.
/// </summary>
public interface IMapMarinePoiJs
{
    /// <summary>
    /// Push the bbox+category-filtered POI snapshot. The layer diffs by id
    /// and adds / moves / removes markers accordingly.
    /// </summary>
    Task SetMarinePoisAsync(MarinePoiPayload[] pois);

    /// <summary>Toggle visibility of the layer without dropping the
    /// marker state, so a re-show doesn't have to refetch.</summary>
    Task SetMarinePoisVisibleAsync(bool visible);
}
