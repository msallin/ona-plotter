using System.Diagnostics.CodeAnalysis;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page's two states: before its chart has opened, when the helm can use
/// all that needs none (the MOB button, the HUD, the Layers panel's settings),
/// and after.
/// </summary>
public partial class Map
{
    /// <summary>The chart with what draws on it; null until the engine has
    /// loaded (<see cref="StartAsync"/>), and set whole. <c>_live!</c> is for
    /// what cannot come before it: calls of the chart and the live data, an open
    /// edit, and the controls that only it brings (the chart rows and chips, the
    /// opacity of the rain radar, the forecast bar). The rest of the Layers
    /// panel, the HUD and the buttons can come first, and ask. It stays when the
    /// page is left: its layers then take every call in silence.</summary>
    private LiveChart? _live;

    /// <summary>The chart's layers; silent before the chart has opened and
    /// after the page is left. Read at each call, never kept.</summary>
    private MapLayers Layers => _live?.Map.Layers ?? MapLayers.Silent;

    /// <summary>What the helm is told who asks for the chart before it has
    /// opened.</summary>
    internal const string ChartNotReady = "The chart is not ready yet; try again in a moment";

    /// <summary>For what the helm can ask for before the chart has opened and
    /// only a chart can do. Tells the helm when it is not there yet: a tap that
    /// does nothing looks like a dead button.</summary>
    [MemberNotNullWhen(true, nameof(_live))]
    private bool IsChartOpen()
    {
        if (_live is not null) return true;
        Toasts.Error(ChartNotReady);
        return false;
    }

    /// <summary>The map of this visit and the controllers that draw on it. Each
    /// owns a slice of what it has drawn, so that the page only hands on data
    /// and the helm's actions.</summary>
    private sealed class LiveChart(MapSession map)
    {
        public MapSession Map { get; } = map;

        /// <summary>Whether the engine has lost its GPU context, and when it is
        /// asked to rebuild itself.</summary>
        public required MapEngineRestart EngineRestart { get; init; }

        /// <summary>The server's anchor.</summary>
        public required ServerAnchorController Anchor { get; init; }

        /// <summary>Dims the course while it is being stopped, also for a stop
        /// started on another page before the chart opened.</summary>
        public required CourseStopDim StopDim { get; init; }

        /// <summary>The saved routes that are switched on.</summary>
        public required SavedRoutesController SavedRoutes { get; init; }

        /// <summary>The active route: its diff and geometry, and which saved line
        /// it hides.</summary>
        public required ActiveRouteController ActiveRoute { get; init; }

        public required AisLayerController Ais { get; init; }
        public required AtonLayerController Atons { get; init; }

        /// <summary>The OSM marine services: the cache-first render and the
        /// debounced Overpass fetch when the view changes.</summary>
        public required MarinePoiController MarinePoi { get; init; }

        /// <summary>The Crow's Nest points of the view.</summary>
        public required CrowsNestController CrowsNest { get; init; }

        public required RainRadarController RainRadar { get; init; }
        public required ForecastOverlays Forecasts { get; init; }

        /// <summary>What settings decide on the chart (big type, vectors, rings,
        /// radar options, labels, chart filter): pushed whole at the start, then
        /// only what changed.</summary>
        public required MapDisplaySettingsController Display { get; init; }

        public required ServerTrackController ServerTrack { get; init; }
        public required ShipTrack ShipTrack { get; init; }
        public required ChartLayerController Charts { get; init; }

        /// <summary>Draws the waypoints, notes and regions, and shows or hides
        /// the regions. Their dialogs are the page's.</summary>
        public required MapResourceController Resources { get; init; }

        /// <summary>From here the map takes every call in silence, so work that
        /// comes back from a server answer draws nothing, and the chart
        /// controller saves nothing.</summary>
        public void MarkDisposed()
        {
            Charts.MarkDisposed();
            Map.MarkDisposed();
        }

        /// <summary>Ends what still waits for a server, then releases the
        /// engine, which clears the overlays and unhooks the
        /// keyboard.</summary>
        public async ValueTask DisposeAsync()
        {
            await MarinePoi.DisposeAsync();
            await CrowsNest.DisposeAsync();
            Forecasts.Dispose();
            RainRadar.Dispose();
            Map.Dispose();
        }
    }
}
