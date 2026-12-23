using System.Net;
using Bunit;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>What the radar's power and range buttons on the chart send, and
/// what the helm sees of the answer.</summary>
public class MapPageRadarTests
{
    private const string Radars = "/signalk/v2/api/vessels/self/radars";

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    /// <summary>A page with one radar in standby at 1000 m; its requests
    /// land in <paramref name="log"/>: "list" for a read of the radars,
    /// "control body" for a write.</summary>
    private static async Task<MapPageFixture> PageAsync(List<string> log, HttpStatusCode write)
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
                if (path != Radars) return new(HttpStatusCode.NotFound);
                log.Add("list");
                return Json(HttpStatusCode.OK,
                    """{"version":"3.4.0","radars":{"r1":{"name":"HALO","status":"standby","range":1000}}}""");
            },
        };
        page.Settings.ShowRadarHud = true;
        await page.RenderAsync();
        await page.Until(() => page.Cut.FindAll(".radar-hud-power").Count == 1);
        await page.Cut.InvokeAsync(log.Clear);
        return page;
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
}
