using System.Text.Json;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services;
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

    private sealed class CloseBoatRule : SingleAlarmRule
    {
        public override AlarmRuleId Id => AlarmRuleId.Cpa;
        public override int Priority => 1;
        public override bool AutoClear => true;
        public override AlarmInfo Check(AlarmEvaluationContext ctx) =>
            new(Id, "CPA", "Close", AlarmSeverity.Danger, TargetKey: Beacon);
    }

    // A boat that sent no name yet is called a vessel.
    [Test]
    [Arguments("ALPHA", "Snoozed ALPHA for 10 min", "ALPHA alarms back on")]
    [Arguments(null, "Snoozed vessel for 10 min", "Vessel alarms back on")]
    public async Task A_Boats_Alarm_Is_Snoozed_And_Brought_Back(string? name, string snoozed, string back)
    {
        await using var page = new MapPageFixture();
        page.Settings.SnoozeDurationMinutes = 10;
        page.AlarmRules.Add(new CloseBoatRule());
        await page.RenderAsync();

        await page.Cut.InvokeAsync(async () =>
        {
            page.Alarms.Evaluate(page.Signalk.Data, page.Ais.GetAlarmTargets);
            await page.Cut.Instance.OnSnoozeVessel(Beacon, name);
        });
        await Assert.That(page.Told).IsEquivalentTo([snoozed]);
        await Assert.That(page.Alarms.IsSnoozed(Beacon)).IsTrue();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnUnsnoozeVessel(Beacon, name));
        await Assert.That(page.Told).Contains(back);
        await Assert.That(page.Alarms.IsSnoozed(Beacon)).IsFalse();
    }

    // The snooze can run out while the popup is open.
    [Test]
    public async Task What_Is_Not_Snoozed_Any_More_Is_Not_Told_Of()
    {
        await using var page = await new MapPageFixture().RenderAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnUnsnoozeVessel(Beacon, "ALPHA"));

        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    public async Task A_Boat_Without_A_Name_Is_Called_A_Vessel()
    {
        await using var page = new MapPageFixture();
        page.AlarmRules.Add(new AisSartAlarmRule());
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnSnoozeVessel(Beacon, null));
        await Assert.That(page.Told).IsEquivalentTo(["No active alarm on vessel"]);

        page.Ais.Apply(Beacon, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 }));
        await page.Cut.InvokeAsync(() =>
        {
            page.Alarms.Evaluate(page.Signalk.Data, page.Ais.GetAlarmTargets);
            return page.Cut.Instance.OnSnoozeVessel(Beacon, null);
        });

        await Assert.That(page.Told).Contains("Vessel: an emergency can't be snoozed");
    }
}
