using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.History;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The chart picker of the History map: which charts it offers and
/// what a tick puts on the map.</summary>
public sealed class HistoryChartsTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly RecordingMap _map = new();

    public void Dispose() => _ctx.Dispose();

    internal static SignalkChart Chart(string name, params double[]? bounds) => new()
    {
        Identifier = name, Name = name, TilemapUrl = $"https://charts/{name}/{{z}}/{{x}}/{{y}}.png", Bounds = bounds,
    };

    private async Task<IRenderedComponent<HistoryCharts>> StartedAsync(params SignalkChart[] charts)
    {
        _ctx.Services.AddSingleton<IChartApi>(new FakeChartApi(charts));
        var cut = _ctx.Render<HistoryCharts>();
        await Assert.That(cut.FindAll("button")).IsEmpty().Because("nothing is known to offer yet");
        await cut.InvokeAsync(() => cut.Instance.StartAsync(_map));
        return cut;
    }

    private static IEnumerable<string> Listed(IRenderedComponent<HistoryCharts> cut) =>
        cut.FindAll(".history-charts-item").Select(row => row.TextContent.Trim());

    private static Task ViewAsync(IRenderedComponent<HistoryCharts> cut, GeoBounds view) =>
        cut.InvokeAsync(() => cut.Instance.ShowView(view));

    [Test]
    public async Task The_Vector_Base_Map_Is_Not_Offered()
    {
        var cut = await StartedAsync([.. BuiltInCharts.All, BuiltInCharts.VectorBase("https://tiles.example/{z}/{x}/{y}.pbf")]);

        cut.Find("button").Click();

        await Assert.That(Listed(cut)).IsEquivalentTo(["OpenStreetMap", "OpenSeaMap"]);
    }

    [Test]
    public async Task The_Charts_In_View_And_Those_Switched_On_Are_Listed()
    {
        _map.View = [-19, 176, -17, 179];
        var cut = await StartedAsync(Chart("fiji", 170, -25, -170, -10), Chart("solent", -2, 50, -1, 51), Chart("world", null));
        cut.Find("button").Click();
        await Assert.That(Listed(cut)).IsEquivalentTo(["fiji", "world"]);

        cut.FindAll("input")[0].Change(true);
        await ViewAsync(cut, new(50.2, -1.8, 50.8, -1.2));
        await Assert.That(Listed(cut)).IsEquivalentTo(["fiji", "solent", "world"]);
        await Assert.That(cut.Find("button").TextContent.Trim()).IsEqualTo("Charts (1 / 3)");

        cut.FindAll("input")[0].Change(false);
        await Assert.That(Listed(cut)).IsEquivalentTo(["solent", "world"]);

        cut.Find("button").Click();
        await Assert.That(Listed(cut)).IsEmpty();
    }

    [Test]
    public async Task An_Open_List_Without_A_Chart_In_View_Says_So_And_Can_Be_Closed()
    {
        var cut = await StartedAsync(Chart("solent", -2, 50, -1, 51));
        cut.Find("button").Click();

        await ViewAsync(cut, new(-19, 176, -17, 179));
        await Assert.That(cut.Find(".history-empty-msg").TextContent).Contains("No charts cover");

        cut.Find("button").Click();
        await Assert.That(cut.FindAll(".history-charts-panel, button")).IsEmpty();
    }

    [Test]
    public async Task A_Tick_Puts_The_Chart_On_The_Map_And_Another_Takes_It_Off()
    {
        var harbour = Chart("harbour", 8, 47, 9, 48);
        (harbour.MinZoom, harbour.MaxZoom) = (4, 16);
        var cut = await StartedAsync(harbour, Chart("", null));
        cut.Find("button").Click();

        cut.FindAll("input")[0].Change(true);
        cut.FindAll("input")[1].Change(true);
        cut.FindAll("input")[0].Change(false);

        await Assert.That(_map.Calls).IsEquivalentTo([
            "add harbour https://charts/harbour/{z}/{x}/{y}.png 4-16 [8,47,9,48]",
            "add  https://charts//{z}/{x}/{y}.png 0-0 []",
            "remove harbour"]);
    }

    [Test]
    public async Task A_Chart_That_Ona_Cannot_Draw_Is_Listed_With_The_Reason_And_Cannot_Be_Ticked()
    {
        var wms = Chart("harbour", null);
        (wms.Name, wms.Type) = ("", "WMS");
        var cut = await StartedAsync(wms);

        cut.Find("button").Click();

        var row = cut.Find(".chart-item-unsupported");
        await Assert.That(row.TextContent).Contains("harbour").Because("a chart without a name goes by its id");
        await Assert.That(row.GetAttribute("title")).IsNotNullOrEmpty();
        await Assert.That(row.QuerySelector(".chart-format-badge")).IsNotNull();
        await Assert.That(row.QuerySelector("input")!.HasAttribute("disabled")).IsTrue();
    }

    /// <summary>A map of which the picker sees the view and the chart
    /// layers.</summary>
    private sealed class RecordingMap : IHistoryMap
    {
        public double[]? View { get; set; }
        public List<string> Calls { get; } = [];

        public double[]? GetViewportBounds() => View;
        public void AddChartLayer(string id, string url, int minZoom, int maxZoom, double opacity, double[]? bounds) =>
            Calls.Add($"add {id} {url} {minZoom}-{maxZoom} [{string.Join(',', bounds ?? [])}]");
        public void RemoveChartLayer(string id) => Calls.Add($"remove {id}");

        public IMapEngineHealth Health => throw new NotSupportedException();
        public void Init(string elementId, double lat, double lon, int zoom,
            IReadOnlyList<HistoryBaseLayer> baseLayers, IHistoryMapCallbacks callbacks) => throw new NotSupportedException();
        public void SetNightMode(bool enabled) => throw new NotSupportedException();
        public void SetChartTheme(ChartThemeChoice choice) => throw new NotSupportedException();
        public void RefreshPalette() => throw new NotSupportedException();
        public void SetBigType(bool enabled) => throw new NotSupportedException();
        public void SetVectorTileUrl(string url) => throw new NotSupportedException();
        public void SetView(double lat, double lon, int zoom) => throw new NotSupportedException();
        public void SetBoatMarker(double lat, double lon, string color, bool current) => throw new NotSupportedException();
        public void RenderSegments(IReadOnlyList<HistorySegmentRender.SegmentPayload> segments, bool fitBounds) => throw new NotSupportedException();
        public void FitSegment(int segmentIndex) => throw new NotSupportedException();
        public void SetPlaybackMarker(double lat, double lon, string color) => throw new NotSupportedException();
        public void MovePlaybackMarker(double lat, double lon) => throw new NotSupportedException();
        public void HidePlaybackMarker() => throw new NotSupportedException();
        public void Dispose() { }
    }
}
