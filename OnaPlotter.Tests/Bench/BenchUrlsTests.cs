using Bunit;
using OnaPlotter.Components.Bench;
using OnaPlotter.Services;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;
using Microsoft.Extensions.DependencyInjection;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins the bench run addresses and the one-tap list in Settings: every
/// link parses back to the run it names, and each is a full page load.
/// </summary>
public class BenchUrlsTests
{
    [Test]
    public async Task A_Run_Address_Parses_Back_To_Its_Run()
    {
        var href = BenchUrls.Of(BenchPage.History, BenchRunMode.Loop, "Helm iPad", 2, MapEngineKind.Leaflet);

        await Assert.That(href).IsEqualTo("history?bench=loop&device=helm-ipad&run=2&mapEngine=leaflet");
        var absolute = "https://boat.local/signalk-onaplotter/" + href;
        await Assert.That(BenchRequest.FromUri(absolute)).IsEqualTo(new BenchRequest(BenchRunMode.Loop, "helm-ipad", 2));
        await Assert.That(MapEngine.FromQuery(absolute)).IsEqualTo(new MapEngineOverride(MapEngineKind.Leaflet));
    }

    [Test]
    public async Task Leaflet_Takes_History_And_Chart_Page_Loops_A_Soak_And_The_Context_Loss_Run()
    {
        var links = BenchUrls.RunsFor("pi4", MapEngineKind.Leaflet);

        await Assert.That(links.Select(l => l.Href)).IsEquivalentTo(new[]
        {
            "history?bench=loop&device=pi4&run=1&mapEngine=leaflet",
            "history?bench=loop&device=pi4&run=2&mapEngine=leaflet",
            "history?bench=loop&device=pi4&run=3&mapEngine=leaflet",
            "map?bench=loop&device=pi4&run=1&mapEngine=leaflet",
            "map?bench=loop&device=pi4&run=2&mapEngine=leaflet",
            "map?bench=loop&device=pi4&run=3&mapEngine=leaflet",
            "history?bench=soak&device=pi4&run=1&mapEngine=leaflet",
            "history?bench=ctxloss&device=pi4&run=1&mapEngine=leaflet",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_Engine_That_Turns_History_Has_No_Chart_Page_Runs()
    {
        var links = BenchUrls.RunsFor("helm-ipad", MapEngineKind.Gl);
        await Assert.That(links.Count).IsEqualTo(5);
        await Assert.That(links.All(l => l.Href.StartsWith("history?") && l.Href.EndsWith("&mapEngine=gl"))).IsTrue();
    }

    [Test]
    public async Task Settings_Lists_Each_Run_As_A_Full_Page_Load_For_The_Remembered_Device()
    {
        await using var ctx = new BunitContext();
        var store = new MemoryKeyValueStore();
        store.Values[BenchLinks.DeviceKey] = "helm-ipad";
        ctx.Services.AddSingleton<IKeyValueStore>(store);

        var cut = ctx.Render<BenchLinks>(p => p.Add(x => x.Engines, [MapEngineKind.Leaflet]));

        var links = cut.FindAll("[data-bench-link]");
        await Assert.That(links.Count).IsEqualTo(8);
        await Assert.That(links.All(a => a.GetAttribute("target") == "_top")).IsTrue();
        await Assert.That(links[0].GetAttribute("href")).IsEqualTo("history?bench=loop&device=helm-ipad&run=1&mapEngine=leaflet");

        cut.Find("#bench-device").Change("Pi 4");
        await Assert.That(store.Values[BenchLinks.DeviceKey]).IsEqualTo("pi-4");
        await Assert.That(cut.FindAll("[data-bench-link]")[0].GetAttribute("href")).Contains("device=pi-4");
    }

    [Test]
    public async Task Without_A_Remembered_Device_Links_Say_Unknown()
    {
        await using var ctx = new BunitContext();
        ctx.Services.AddSingleton<IKeyValueStore>(new MemoryKeyValueStore());
        var cut = ctx.Render<BenchLinks>(p => p.Add(x => x.Engines, [MapEngineKind.Leaflet]));
        await Assert.That(cut.FindAll("[data-bench-link]")[0].GetAttribute("href")).Contains("device=unknown");
    }
}
