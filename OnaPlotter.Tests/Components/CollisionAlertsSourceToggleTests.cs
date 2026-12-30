using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Settings;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the Settings CPA card's "Use the server's Collision
/// Alerts plugin" switch: it reflects and writes the setting, and the
/// status line tells the helm where CPA alarms come from right now.
/// </summary>
public class CollisionAlertsSourceToggleTests
{
    private static (IRenderedComponent<CollisionAlertsSourceToggle> cut, FakeSettings settings,
        FakeCollisionAlertSource source, FakeSignalkClient client)
        Render(BunitContext ctx, bool enabled = true,
            CollisionAlertsPresence presence = CollisionAlertsPresence.Absent, bool connected = true)
    {
        var settings = new FakeSettings { UseServerCollisionAlerts = enabled };
        var source = new FakeCollisionAlertSource { Presence = presence };
        var client = new FakeSignalkClient();
        if (connected) client.Connect();
        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton<ICollisionAlertSource>(source);
        ctx.Services.AddSingleton<ISignalkClient>(client);
        ctx.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        return (ctx.Render<CollisionAlertsSourceToggle>(), settings, source, client);
    }

    private static readonly IReadOnlySet<string> NoneOff = new HashSet<string>();

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task SwitchedOff_PromisesThePluginsAlarmsOnlyWhileTheyShow(bool hidden, bool promised)
    {
        using var ctx = new BunitContext();
        var (cut, settings, _, _) = Render(ctx, enabled: false);
        if (hidden)
        {
            settings.DisabledAlarmRulesSet.Add("CPA SERVER");
            settings.InvokeOnSettingsChanged();
        }

        await Assert.That(cut.Find(".collision-alerts-source").TextContent.Contains("plugin's alarms still show"))
            .IsEqualTo(promised);
    }

    [Test]
    public async Task Switch_ReflectsTheSetting()
    {
        using var ctx = new BunitContext();
        var (cut, _, _, _) = Render(ctx, enabled: false);
        await Assert.That(cut.Find("#server-collision-alerts-switch").HasAttribute("checked")).IsFalse();
    }

    [Test]
    public async Task Toggling_WritesTheSetting_AndUpdatesTheLine()
    {
        using var ctx = new BunitContext();
        var (cut, settings, _, _) = Render(ctx, enabled: true, presence: CollisionAlertsPresence.Active);

        cut.Find("#server-collision-alerts-switch").Change(false);

        await Assert.That(settings.UseServerCollisionAlerts).IsFalse();
        await Assert.That(cut.Find(".collision-alerts-source").TextContent).StartsWith("Off:");
    }

    [Test]
    [Arguments(CollisionAlertsPresence.Active, "Plugin active")]
    [Arguments(CollisionAlertsPresence.Stale, "Plugin found")]
    [Arguments(CollisionAlertsPresence.Absent, "Plugin not found")]
    public async Task StatusLine_FollowsPresence(CollisionAlertsPresence presence, string lead)
    {
        using var ctx = new BunitContext();
        var (cut, _, _, _) = Render(ctx, presence: presence);
        await Assert.That(cut.Find(".collision-alerts-source").TextContent).StartsWith(lead);
    }

    [Test]
    public async Task StatusText_EveryPresenceHasALine()
    {
        foreach (var p in Enum.GetValues<CollisionAlertsPresence>())
        {
            await Assert.That(CollisionAlertsSourceToggle.StatusText(true, p, CollisionAlertsQuiet.None, NoneOff)).IsNotEmpty();
            await Assert.That(CollisionAlertsSourceToggle.StatusText(false, p, CollisionAlertsQuiet.None, NoneOff)).StartsWith("Off:");
        }
    }

    [Test]
    [Arguments(CollisionAlertsQuiet.Paused, "Collision Alerts plugin paused — this plotter's CPA alarm is active.")]
    [Arguments(CollisionAlertsQuiet.Region, "Collision Alerts plugin quiet inside a silent region — this plotter's CPA alarm is active.")]
    [Arguments(CollisionAlertsQuiet.Moored, "Collision Alerts plugin quiet while moored — this plotter's CPA alarm is active.")]
    [Arguments(CollisionAlertsQuiet.Anchored, "Collision Alerts plugin quiet at anchor — this plotter's CPA alarm is active.")]
    [Arguments(CollisionAlertsQuiet.Other, "Collision Alerts plugin quiet — this plotter's CPA alarm is active.")]
    public async Task StatusText_QuietReasons(CollisionAlertsQuiet quiet, string expected)
    {
        await Assert.That(CollisionAlertsSourceToggle.StatusText(true, CollisionAlertsPresence.Quiet, quiet, NoneOff))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task StatusLine_RefreshesWhileOpen_AndUnsubscribesOnDispose()
    {
        using var ctx = new BunitContext();
        var (cut, _, source, client) = Render(ctx, presence: CollisionAlertsPresence.Absent);

        source.Presence = CollisionAlertsPresence.Quiet;
        source.Quiet = CollisionAlertsQuiet.Paused;
        client.RaiseDataChanged();
        cut.WaitForState(() => cut.Find(".collision-alerts-source").TextContent.StartsWith("Collision Alerts plugin paused"));

        cut.Instance.Dispose();
        source.Presence = CollisionAlertsPresence.Absent;
        client.RaiseDataChanged();
        await Assert.That(cut.Find(".collision-alerts-source").TextContent).StartsWith("Collision Alerts plugin paused");
    }

    private static FakeTimeProvider Clock(BunitContext ctx) =>
        (FakeTimeProvider)ctx.Services.GetRequiredService<TimeProvider>();

    [Test]
    public async Task ManyValuesWithinASecond_ReadThePluginAtTheStartAndAtTheEnd()
    {
        using var ctx = new BunitContext();
        var (cut, _, source, client) = Render(ctx);
        int reads = source.PresenceReads;

        for (int i = 0; i < 50; i++) client.RaiseDataChanged();
        await Assert.That(source.PresenceReads).IsEqualTo(reads + 1);

        source.Presence = CollisionAlertsPresence.Stale;
        client.RaiseDataChanged();
        Clock(ctx).Advance(TimeSpan.FromSeconds(1));
        cut.WaitForState(() => cut.Find(".collision-alerts-source").TextContent.StartsWith("Plugin found"));
        await Assert.That(source.PresenceReads).IsEqualTo(reads + 2);
    }

    private const string NotConnected = "Not connected: this plotter raises every CPA alarm itself.";

    [Test]
    public async Task WithoutALink_NothingIsSaidAboutThePlugin_UntilItIsUp()
    {
        using var ctx = new BunitContext();
        var (cut, _, _, client) = Render(ctx, connected: false);
        await Assert.That(cut.Find(".collision-alerts-source").TextContent).IsEqualTo(NotConnected);

        client.Connect();

        cut.WaitForState(() => cut.Find(".collision-alerts-source").TextContent.StartsWith("Plugin not found"));
    }

    [Test]
    public async Task ALostConnection_ShowsAtOnce()
    {
        using var ctx = new BunitContext();
        var (cut, _, _, client) = Render(ctx, presence: CollisionAlertsPresence.Active);
        client.RaiseDataChanged();

        client.Disconnect();

        cut.WaitForState(() => cut.Find(".collision-alerts-source").TextContent == NotConnected);
    }

    [Test]
    public async Task CpaSwitchNote_ExplainsWhatTheSwitchHides()
    {
        await Assert.That(CollisionAlertsSourceToggle.CpaSwitchNote(new HashSet<string>())).IsNull();
        await Assert.That(CollisionAlertsSourceToggle.CpaSwitchNote(new HashSet<string> { "CPA", "CPA SERVER" }))
            .Contains("hidden on this plotter");
        // Upgrade: CPA was off before the plugin's alarms had their own key.
        await Assert.That(CollisionAlertsSourceToggle.CpaSwitchNote(new HashSet<string> { "CPA" }))
            .Contains("still show");
    }

    [Test]
    public async Task CpaSwitchNote_FollowsTheSettings()
    {
        using var ctx = new BunitContext();
        var (cut, settings, _, _) = Render(ctx);
        await Assert.That(cut.FindAll(".collision-alerts-cpa-switch").Count).IsEqualTo(0);

        settings.DisabledAlarmRulesSet.Add("CPA");
        settings.DisabledAlarmRulesSet.Add("CPA SERVER");
        settings.InvokeOnSettingsChanged();

        cut.WaitForState(() => cut.FindAll(".collision-alerts-cpa-switch").Count == 1);
        await Assert.That(cut.Find(".collision-alerts-cpa-switch").TextContent).Contains("hidden on this plotter");
    }

    // --- sailing area -------------------------------------------------

    [Test]
    [Arguments(CollisionAlertsPreset.Harbour, "In harbour")]
    [Arguments(CollisionAlertsPreset.Coastal, "Along the coast")]
    [Arguments(CollisionAlertsPreset.Offshore, "Offshore")]
    public async Task StatusText_NamesThePluginsSailingArea(CollisionAlertsPreset preset, string name)
    {
        // Named as on the plugin's own settings page.
        await Assert.That(CollisionAlertsSourceToggle.StatusText(true, CollisionAlertsPresence.Active,
                CollisionAlertsQuiet.None, NoneOff, preset))
            .EndsWith($" Sailing area: {name}.");
    }

    [Test]
    public async Task StatusText_NoPreset_NoSailingArea()
    {
        // Plugin 0.10.1 sends no status heartbeat.
        await Assert.That(CollisionAlertsSourceToggle.StatusText(true, CollisionAlertsPresence.Active,
                CollisionAlertsQuiet.None, NoneOff))
            .DoesNotContain("Sailing area");
    }

    [Test]
    public async Task StatusText_OffOrAbsent_NoSailingArea()
    {
        await Assert.That(CollisionAlertsSourceToggle.StatusText(false, CollisionAlertsPresence.Active,
                CollisionAlertsQuiet.None, NoneOff, CollisionAlertsPreset.Coastal))
            .DoesNotContain("Sailing area");
        await Assert.That(CollisionAlertsSourceToggle.StatusText(true, CollisionAlertsPresence.Absent,
                CollisionAlertsQuiet.None, NoneOff, CollisionAlertsPreset.Coastal))
            .DoesNotContain("Sailing area");
    }

    [Test]
    public async Task StatusLine_ShowsTheHeartbeatsPreset()
    {
        using var ctx = new BunitContext();
        var (cut, _, _, client) = Render(ctx, presence: CollisionAlertsPresence.Active);
        client.Data.ApplyCollisionAlertsStatus(new CollisionAlertsStatus(
            true, CollisionAlertsPreset.Offshore, CollisionAlertsQuiet.None, TestClock.FixedUtcNow));
        client.RaiseDataChanged();

        cut.WaitForState(() => cut.Find(".collision-alerts-source").TextContent.EndsWith("Sailing area: Offshore."));
        await Assert.That(cut.Find(".collision-alerts-source").TextContent).EndsWith("Sailing area: Offshore.");
    }
    // --- another plugin raising CPA alarms (SK Derived Data) -----------

    [Test]
    public async Task OtherPublisher_None_NoLine()
    {
        using var ctx = new BunitContext();
        var (cut, _, _, _) = Render(ctx, presence: CollisionAlertsPresence.Active);
        await Assert.That(cut.FindAll(".collision-alerts-other-publisher")).IsEmpty();
    }

    [Test]
    public async Task OtherPublisher_DerivedData_ToldToSwitchItOff()
    {
        // Derived Data alone on the server: the plugin line says not found,
        // the extra line says who else raises CPA alarms.
        using var ctx = new BunitContext();
        var (cut, _, source, client) = Render(ctx);
        source.OtherCpaPublisher = "SK Derived Data";
        client.RaiseDataChanged();

        await Assert.That(cut.Find(".collision-alerts-source").TextContent).StartsWith("Plugin not found");
        await Assert.That(cut.Find(".collision-alerts-other-publisher").TextContent).IsEqualTo(
            "SK Derived Data is also raising CPA alarms; turn its CPA notifications off to avoid duplicates.");

        source.OtherCpaPublisher = null;
        Clock(ctx).Advance(TimeSpan.FromSeconds(1));
        client.RaiseDataChanged();
        await Assert.That(cut.FindAll(".collision-alerts-other-publisher")).IsEmpty();
    }
}
