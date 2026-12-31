using System.Net;
using Bunit;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>The page's tick on the AIS timer, which comes without a message of
/// the server: a step that fails keeps none of the others back.</summary>
public class MapPageAisTickTests
{
    private const string Self = "vessels.self";
    private const string OnChart = """{"latitude":47.01,"longitude":8}""";

    private static async Task TickAsync(MapPageFixture page)
    {
        page.Time.Advance(AisPushTimer.Interval);
        await page.Cut.InvokeAsync(() => { });
    }

    [Test]
    public async Task Vessels_The_Chart_Refuses_Are_Told_Once_And_Hold_Back_Neither_Buoys_Nor_Readouts()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ReceiveAsync(Self, ("environment.tide.heightLow", "0.1"),
            ("environment.tide.timeLow", $"\"{page.Time.GetUtcNow().AddHours(2):yyyy-MM-ddTHH:mm:ssZ}\""));
        await page.Until(() => page.Cut.FindAll(".depth-tide-time").Count == 1);
        string countdown = await page.Cut.InvokeAsync(Countdown);
        HashSet<Guid> toasts = [];
        page.Toasts.OnChanged += () =>
            toasts.UnionWith(page.Toasts.Active.Where(t => t.Message == TickFailureReporter.ToastMessage).Select(t => t.Id));
        page.Refuse("UpdateAisTargets");
        await page.SendAsync("atons.urn:mrn:imo:mmsi:992111111", ("navigation.position", OnChart));

        // The countdown is in minutes.
        for (int i = 0; i < 21; i++) await TickAsync(page);

        await Assert.That(await page.Cut.InvokeAsync(Countdown)).IsNotEqualTo(countdown);
        await Assert.That(((Array)page.LastCall("SetAtons")![0]!).Length).IsEqualTo(1);
        await Assert.That(page.LoggedErrors).IsEquivalentTo(["[data tick] vessels failed"]);
        await Assert.That(toasts.Count).IsEqualTo(1);

        page.Mend("UpdateAisTargets");
        await TickAsync(page);
        page.Refuse("UpdateAisTargets");
        await page.SendAsync("vessels.urn:mrn:imo:mmsi:123456789", ("navigation.position", OnChart));
        await TickAsync(page);

        await Assert.That(page.LoggedErrors.Count()).IsEqualTo(2);
        await Assert.That(toasts.Count).IsEqualTo(2);

        string Countdown() => page.Cut.Find(".depth-tide-time").TextContent;
    }

    [Test]
    public async Task An_Anchor_Raise_That_Cannot_Be_Followed_Does_Not_Hold_Back_The_Vessels()
    {
        await using var page = new MapPageFixture
        {
            Answer = r => r.Method == HttpMethod.Put ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)) : null,
        };
        await page.RenderAsync();
        await page.ReceiveAsync(Self, ("navigation.anchor.position", OnChart), ("navigation.anchor.maxRadius", "50"));
        await page.Until(() => page.Cut.FindAll("button[title='Raise anchor (A)']").Count == 1);
        await page.ClickAsync("Raise anchor (A)");
        await page.ClickElementAsync(".map-controls button[title='Tap again to raise anchor']");
        await page.SendAsync("vessels.urn:mrn:imo:mmsi:123456789", ("navigation.position", OnChart));
        int pushes = page.Calls.GetValueOrDefault("UpdateAisTargets");
        // The server says nothing more, so the raise is given up on this tick.
        page.Toasts.OnChanged += () =>
        {
            if (page.Told.Contains("Anchor raise not confirmed by server - still anchored")) throw new InvalidOperationException("broken");
        };

        for (int i = 0; i < 3; i++) await TickAsync(page);

        await Assert.That(page.LoggedErrors).Contains("[data tick] anchor message failed");
        await Assert.That(page.Calls["UpdateAisTargets"]).IsGreaterThan(pushes);
    }
}
