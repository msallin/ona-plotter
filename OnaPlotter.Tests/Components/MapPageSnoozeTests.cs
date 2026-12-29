using System.Text.Json;
using Bunit;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests.Components;

/// <summary>The Snooze of a target's popup: what the page answers.</summary>
public class MapPageSnoozeTests
{
    private const string Beacon = "vessels.urn:mrn:imo:mmsi:970123456";

    private static async Task<string?> SnoozeAsync(MapPageFixture page, string context) =>
        await page.Cut.InvokeAsync(async () =>
        {
            page.Alarms.Evaluate(page.Signalk.Data, page.Ais.GetAlarmTargets);
            await page.Cut.Instance.OnSnoozeVessel(context, "ALPHA");
            return page.Toasts.Active.Single().Message;
        });

    [Test]
    public async Task An_Emergency_Is_Not_Said_To_Be_Snoozed()
    {
        await using var page = new MapPageFixture();
        page.AlarmRules.Add(new AisSartAlarmRule());
        await page.RenderAsync();
        page.Ais.Apply(Beacon, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 }));

        await Assert.That(await SnoozeAsync(page, Beacon)).IsEqualTo("ALPHA: an emergency can't be snoozed");
    }

    [Test]
    public async Task A_Target_Without_An_Alarm_Has_Nothing_To_Snooze()
    {
        await using var page = await new MapPageFixture().RenderAsync();

        await Assert.That(await SnoozeAsync(page, Beacon)).IsEqualTo("No active alarm on ALPHA");
    }
}
