using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>What the chart page starts an engine with, with a stand-in for
/// each part of the page a test does not name.</summary>
internal static class TestMapInit
{
    public static MapInitRequest At(double lat, double lon, int zoom = 14, bool slowClient = false, int maxZoom = 23,
        IMapPageCallbacks? callbacks = null, IEditSessionState? edits = null, IMapPopupHost? popups = null) =>
        new("mapDiv", lat, lon, zoom, new object(), slowClient, new MapInitOptions(maxZoom, ["#000"]),
            callbacks ?? new FakeMapPageCallbacks(), edits ?? new FakeEditSession(), popups ?? new FakePopupHost());
}

/// <summary>The edit the page has in progress, or not.</summary>
internal sealed class FakeEditSession : IEditSessionState
{
    public bool IsActive { get; set; }
}
