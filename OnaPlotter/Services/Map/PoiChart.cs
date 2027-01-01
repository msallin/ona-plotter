using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The chart's two layers of points of interest, kept together so that what
/// both sources have is drawn once (<see cref="CrowsNestMerge"/>). Only what
/// is drawn now is merged, so with one of the two off nothing is hidden.
/// </summary>
public sealed class PoiChart(IMapLayerSource map, ILogger<PoiChart> logger)
{
    private MarinePoiPayload[] _osm = [];
    private CrowsNestPoint[] _points = [];
    // The view the OSM POIs were read for, which comes with every view change.
    private GeoBounds? _view;
    // What each layer was given last.
    private MarinePoiPayload[]? _osmDrawn;
    private CrowsNestMark[]? _marksDrawn;

    public void SetOsm(MarinePoiPayload[] pois, GeoBounds view)
    {
        _osm = pois;
        _view = view;
        Push();
    }

    /// <param name="points">Of the ticked types only.</param>
    public void SetCrowsNest(CrowsNestPoint[] points)
    {
        // A helm without the plugin pays nothing at a new view.
        if (points.Length == 0 && _points.Length == 0) return;
        _points = points;
        Push();
    }

    private void Push()
    {
        var (osm, marks) = CrowsNestMerge.Merge(_osm, _points, _view);
        var layers = map.Layers;
        // Crow's Nest first, and its failure kept here: neither layer's stops
        // the other, and the OSM layer's still reaches its controller.
        if (marks != _marksDrawn)
        {
            try
            {
                layers.CrowsNest.SetPoints(marks);
                _marksDrawn = marks;
            }
            catch (Exception ex)
            {
                _marksDrawn = null;
                logger.LogWarning(ex, "[crows-nest] draw failed");
            }
        }
        if (osm != _osmDrawn)
        {
            _osmDrawn = null;
            layers.MarinePoi.SetMarinePois(osm);
            _osmDrawn = osm;
        }
    }
}
