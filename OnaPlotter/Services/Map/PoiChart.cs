using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The chart's two layers of points of interest, kept together so that what
/// both sources have is drawn once (<see cref="CrowsNestMerge"/>). Only what
/// is drawn now is merged, so with one of the two off nothing is hidden.
/// </summary>
public sealed class PoiChart(IMapLayerSource map)
{
    private MarinePoiPayload[] _osm = [];
    private CrowsNestPoint[] _points = [];

    public void SetOsm(MarinePoiPayload[] pois)
    {
        _osm = pois;
        Push();
    }

    /// <param name="points">Of the ticked types only.</param>
    public void SetCrowsNest(CrowsNestPoint[] points)
    {
        _points = points;
        Push();
    }

    private void Push()
    {
        var (osm, marks) = CrowsNestMerge.Merge(_osm, _points);
        var layers = map.Layers;
        layers.MarinePoi.SetMarinePois(osm);
        layers.CrowsNest.SetPoints(marks);
    }
}
