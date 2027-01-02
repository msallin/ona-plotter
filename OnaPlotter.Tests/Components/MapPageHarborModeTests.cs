using System.Net;
using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>The Harbour switch of the chart's menu: the setting that mutes the
/// CPA alarm, the chart and the server's collision alarms change together. A
/// switch the chart refuses ends with Harbour mode off.</summary>
public class MapPageHarborModeTests
{
    private const string Self = "vessels.self";

    /// <summary>A page with a moored boat on the chart and the Collision
    /// Alerts plugin at work; its pause writes land in
    /// <paramref name="paused"/> and are answered by
    /// <paramref name="answer"/>.</summary>
    private static async Task<MapPageFixture> PageAsync(List<string> paused, Task<HttpStatusCode> answer)
    {
        var page = new MapPageFixture()
        {
            Answer = async r =>
            {
                if (r.Method != HttpMethod.Put || !r.RequestUri!.AbsolutePath.EndsWith("/collisionAlerts/paused", StringComparison.Ordinal))
                    return new(HttpStatusCode.NotFound);
                paused.Add(await r.Content!.ReadAsStringAsync());
                return new(await answer);
            },
        };
        await page.RenderAsync();
        await page.ReceiveAsync("vessels.urn:mrn:imo:mmsi:123456789",
            ("navigation.position", """{"latitude":47.01,"longitude":8}"""), ("navigation.state", "\"moored\""));
        await page.Until(() =>
        {
            page.Time.Advance(TimeSpan.FromSeconds(1));
            return page.Calls.ContainsKey("UpdateAisTargets");
        });
        await page.ReceiveAsync(Self, ("navigation.collisionAlerts.status", """{"evaluating":true}"""));
        return page;
    }

    private static Task ToggleAsync(MapPageFixture page) =>
        page.Cut.InvokeAsync(() => page.Cut.FindComponent<MapControls>().Instance.OnToggleHarborMode.InvokeAsync());

    private static int Count(MapPageFixture page, string call) => page.Calls.GetValueOrDefault(call);

    [Test]
    public async Task The_Chart_Follows_Harbor_Mode_Without_Waiting_For_The_Server()
    {
        List<string> paused = [];
        var server = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var page = await PageAsync(paused, server.Task);
        int pushes = await page.Cut.InvokeAsync(() => Count(page, "UpdateAisTargets"));

        var toggle = ToggleAsync(page);
        await page.Until(() => paused.Count == 1);

        await Assert.That(page.Settings.HarborMode).IsTrue();
        await Assert.That(await page.Cut.InvokeAsync(() => Count(page, "UpdateAisTargets"))).IsEqualTo(pushes + 1);
        await Assert.That(await page.Cut.InvokeAsync(() =>
            page.Log.Last(c => c.Function == "SetHarborMode").Arguments[0] is true)).IsTrue();

        server.SetResult(HttpStatusCode.OK);
        await toggle;
        await Assert.That(paused).IsEquivalentTo(["""{"value":1}"""]);
        await Assert.That(page.Toasts.Active).IsEmpty();
    }

    [Test]
    public async Task A_Chart_That_Refuses_Leaves_The_Collision_Alarms_On()
    {
        List<string> paused = [];
        await using var page = await PageAsync(paused, Task.FromResult(HttpStatusCode.OK));
        page.Fail("SetHarborMode");

        await ToggleAsync(page);

        await Assert.That(page.Settings.HarborMode).IsFalse();
        await Assert.That(paused).IsEmpty();
        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level)))
            .IsEquivalentTo([("The chart did not follow the Harbour switch. Harbour mode is off.", ToastLevel.Error)]);
    }

    // Paused on another plotter.
    [Test]
    public async Task The_Chip_Of_Paused_Server_Alarms_Brings_Them_Back_Once_Confirmed()
    {
        List<string> paused = [];
        await using var page = await PageAsync(paused, Task.FromResult(HttpStatusCode.OK));
        await page.ReceiveAsync(Self, ("navigation.collisionAlerts.paused", "1"));
        await page.Until(() => page.Cut.FindAll("button.collision-quiet-chip").Count == 1);

        await page.ClickElementAsync("button.collision-quiet-chip");

        await Assert.That(page.Confirmations.CallCount).IsEqualTo(1);
        await Assert.That(paused).IsEquivalentTo(["""{"value":0}"""]);
    }
}
