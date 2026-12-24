using System.Net;
using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests.Components;

/// <summary>The Harbor switch of the chart's menu: the setting that mutes the
/// CPA alarm, the chart and the server's collision alarms change together. A
/// switch the chart refuses ends with Harbor mode off.</summary>
public class MapPageHarborModeTests
{
    private const string Self = "vessels.self";

    /// <summary>A Leaflet page with a moored boat on the chart and the
    /// Collision Alerts plugin at work; its
    /// pause writes land in <paramref name="paused"/> and are answered by
    /// <paramref name="answer"/>.</summary>
    private static async Task<MapPageFixture> PageAsync(List<string> paused, Task<HttpStatusCode> answer)
    {
        var page = new MapPageFixture(MapEngineKind.Leaflet)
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
            return page.LeafletCalls.ContainsKey("updateAisTargets");
        });
        await PluginReportsAsync(page);
        return page;
    }

    private static Task PluginReportsAsync(MapPageFixture page) =>
        page.ReceiveAsync(Self, ("navigation.collisionAlerts.status", """{"evaluating":true}"""));

    private static Task ToggleAsync(MapPageFixture page) =>
        page.Cut.InvokeAsync(() => page.Cut.FindComponent<MapControls>().Instance.OnToggleHarborMode.InvokeAsync());

    private static int Count(MapPageFixture page, string call) => page.LeafletCalls.GetValueOrDefault(call);

    [Test]
    public async Task The_Chart_Follows_Harbor_Mode_Without_Waiting_For_The_Server()
    {
        List<string> paused = [];
        var server = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var page = await PageAsync(paused, server.Task);
        int pushes = await page.Cut.InvokeAsync(() => Count(page, "updateAisTargets"));

        var toggle = ToggleAsync(page);
        await page.Until(() => paused.Count == 1);

        await Assert.That(page.Settings.HarborMode).IsTrue();
        await Assert.That(await page.Cut.InvokeAsync(() => Count(page, "updateAisTargets"))).IsEqualTo(pushes + 1);
        await Assert.That(await page.Cut.InvokeAsync(() =>
            page.LeafletLog.Last(c => c.Identifier == "setHarborMode").Arguments[0] is true)).IsTrue();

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
        var chart = page.HoldLeaflet("setHarborMode");

        var toggle = ToggleAsync(page);
        // The plugin's next report finds Harbor mode on: it is paused.
        await PluginReportsAsync(page);
        await page.Until(() => paused.Count == 1);
        chart.SetException(new JSException("chart broken"));
        await toggle;

        await Assert.That(page.Settings.HarborMode).IsFalse();
        await Assert.That(paused).IsEquivalentTo(["""{"value":1}""", """{"value":0}"""],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level)))
            .IsEquivalentTo([("The chart did not follow the Harbor switch. Harbor mode is off.", ToastLevel.Error)]);
    }
}
