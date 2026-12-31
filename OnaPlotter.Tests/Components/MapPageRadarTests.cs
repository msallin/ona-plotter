using OnaPlotter.Engine.Layers.Radar;
using System.Net;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Components;

/// <summary>What the helm sees when a radar command fails or goes through:
/// the overlay's tick in Layers and the power and range buttons on the
/// chart.</summary>
public class MapPageRadarTests
{
    private const string Radars = "/signalk/v2/api/vessels/self/radars";

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private string _status = "standby";

    private void Transmit() => _status = "transmit";

    /// <summary>A page with one radar in standby at 1000 m; its requests
    /// land in <paramref name="log"/>: "list" for a read of the radars,
    /// "control body" for a write.</summary>
    private async Task<MapPageFixture> PageAsync(List<string> log, HttpStatusCode write)
    {
        var page = new MapPageFixture
        {
            Answer = async r =>
            {
                string path = r.RequestUri!.AbsolutePath;
                if (r.Method == HttpMethod.Put && path.StartsWith(Radars + "/r1/controls/", StringComparison.Ordinal))
                {
                    log.Add($"{path[(path.LastIndexOf('/') + 1)..]} {await r.Content!.ReadAsStringAsync()}");
                    return Json(write, """{"message":"radar busy"}""");
                }
                if (path == Radars + "/r1/capabilities")
                    return Json(HttpStatusCode.OK, """{"spokesPerRevolution":2048,"maxSpokeLength":1024}""");
                if (path != Radars) return new(HttpStatusCode.NotFound);
                log.Add("list");
                return Json(HttpStatusCode.OK,
                    $$$$"""{"version":"3.4.0","radars":{"r1":{"name":"HALO","status":"{{{{_status}}}}","range":1000}}}""");
            },
        };
        page.Settings.ShowRadarHud = true;
        await page.RenderAsync();
        await page.Until(() => page.Cut.FindAll(".radar-hud-power").Count == 1);
        await page.Cut.InvokeAsync(log.Clear);
        return page;
    }

    [Test]
    public async Task The_Radar_Keeps_No_Hold_On_A_Page_That_Was_Left()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.LeaveAsync();

        var radar = page.Radar;

        await Assert.That(radar.OnError!.Target).IsSameReferenceAs(page.Toasts);
        await Assert.That(radar.OnWarning!.Target).IsSameReferenceAs(page.Toasts);
    }

    [Test]
    public async Task The_Radars_Are_Read_Again_While_The_Page_Is_Up()
    {
        List<string> log = [];
        await using var page = await PageAsync(log, HttpStatusCode.OK);

        await page.Until(() =>
        {
            page.Time.Advance(RadarOverlayManager.PollInterval);
            return log.Contains("list");
        });
    }

    [Test]
    public async Task A_Radar_That_Was_On_Is_Drawn_On_The_Chart_Of_The_Next_Visit()
    {
        Transmit();
        await using var page = await PageAsync([], HttpStatusCode.OK);
        await page.Until(() => Drawn() == 1);

        await page.LeaveAsync();
        await page.OpenAsync();
        await page.ReadyAsync();

        await page.Until(() => Drawn() == 1);

        int Drawn() => ((RadarLayer)page.Layers.Radar.Overlays).Pictures.Count;
    }

    private sealed class BrokenHost : IRadarOverlayHost
    {
        public event Action<string, RadarStreamState>? SpokeStreamStateChanged { add { } remove { } }
        public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default) =>
            throw new InvalidOperationException("chart broke");
        public Task StopOverlayAsync(string radarId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> UpdateAntennaOffsetAsync(string radarId, RadarAntennaOffset offset, CancellationToken ct = default) =>
            Task.FromResult(false);
    }

    [Test]
    public async Task A_Tick_The_Chart_Cannot_Follow_Is_Told_To_The_Helm()
    {
        await using var page = await PageAsync([], HttpStatusCode.OK);
        page.RadarHost.Attach(new BrokenHost());

        await page.ToggleLayerAsync("Radars", "HALO", true);

        await page.Until(() => page.Told.Contains("Radar overlay change failed"));
        await page.Until(() => !page.Cut.FindAll(".chart-item input[type=checkbox]")
            .Any(box => box.HasAttribute("checked") && box.Closest(".chart-item")!.TextContent.Contains("HALO")));
    }

    [Test]
    [Arguments("Transmit", """power {"value":2}""", "Radar power change failed: radar busy")]
    [Arguments("Range up", """range {"value":1500}""", "Radar range change failed: radar busy")]
    public async Task A_Radar_Button_Sends_Its_Value_And_Reads_The_Radars_Again_Unless_Refused(
        string button, string sent, string refused)
    {
        List<string> log = [];
        await using (var page = await PageAsync(log, HttpStatusCode.OK))
        {
            await page.ClickAsync(button);
            await Assert.That(log).IsEquivalentTo([sent, "list"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(page.Toasts.Active).IsEmpty();
        }

        log.Clear();
        await using (var page = await PageAsync(log, HttpStatusCode.BadRequest))
        {
            await page.ClickAsync(button);
            await Assert.That(log).IsEquivalentTo([sent]);
            await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level))).IsEquivalentTo([(refused, ToastLevel.Error)]);
        }
    }

    [Test]
    public async Task The_Layers_Panel_Commands_The_Radar_Too()
    {
        List<string> log = [];
        await using var page = await PageAsync(log, HttpStatusCode.OK);

        await page.ClickInLayersAsync("Radars", "HALO", "Start transmitting");
        await page.Cut.InvokeAsync(() => page.Cut.Find(".radar-controls select").ChangeAsync(new() { Value = "1500" }));

        await Assert.That(log.Where(l => l != "list")).IsEquivalentTo(["""power {"value":2}""", """range {"value":1500}"""]);
    }

    // The list is read again each time the panel opens, and a radar that
    // transmits is drawn by itself.
    [Test]
    public async Task A_Radar_The_Chart_Cannot_Draw_Is_Listed_All_The_Same()
    {
        List<string> log = [];
        await using var page = await PageAsync(log, HttpStatusCode.OK);
        page.RadarHost.Attach(new BrokenHost());
        Transmit();

        await page.ClickAsync("Layers panel");

        await page.Until(() => log.Contains("list"));
        await Assert.That(page.Cut.FindComponent<LayersPanel>().Instance.AvailableRadars.Single().Name).IsEqualTo("HALO");
    }
}
