using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Settings;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests.Components;

/// <summary>What the helm sets on the Settings page reaches the settings.</summary>
public sealed class SettingsPageTests
{
    [Test]
    public async Task NightMode_FollowsTheSwitch()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var toggle = ctx.Render<Settings>().FindAll(".form-check")
            .Single(row => row.QuerySelector("label")?.TextContent.Trim() == "Night Mode")
            .QuerySelector("input")!;

        await toggle.ChangeAsync(new() { Value = true });
        await Assert.That(settings.NightMode).IsTrue();

        await toggle.ChangeAsync(new() { Value = false });
        await Assert.That(settings.NightMode).IsFalse();
    }

    [Test]
    public async Task RouteAdvance_FollowsTheServer_AndElseTheSwitch()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var page = ctx.Render<Settings>();
        await page.Find("#auto-advance-switch").ChangeAsync(new() { Value = false });
        await Assert.That(settings.AutoAdvanceWaypoints).IsFalse();

        ctx.Services.GetRequiredService<SignalkClient>().ProcessMessage(
            """{"context":"vessels.self","updates":[{"values":[{"path":"navigation.course.autoAdvance","value":"either"}]}]}""");
        page.WaitForElement("#route-advance-select");
        await Assert.That(page.FindAll("#auto-advance-switch")).IsEmpty();
    }

    [Test]
    public async Task LookAhead_OffersItsSteps_AndTakesTheHelmsPick()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var select = ctx.Render<Settings>().Find("#follow-look-ahead");
        await Assert.That(select.GetAttribute("value")).IsEqualTo("25");
        await Assert.That(string.Join(" ", select.QuerySelectorAll("option").Select(o => o.GetAttribute("value"))))
            .IsEqualTo("0 15 25 35");

        await select.ChangeAsync(new() { Value = "35" });

        await Assert.That(settings.FollowLookAheadPercent).IsEqualTo(35);
    }

    [Test]
    public async Task FollowAgain_IsNeverUntilPicked()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var select = ctx.Render<Settings>().Find("#follow-resume");
        await Assert.That(select.GetAttribute("value")).IsEqualTo("0");
        await Assert.That(string.Join(", ", select.QuerySelectorAll("option").Select(o => o.TextContent)))
            .IsEqualTo("Never, 10 s, 20 s, 30 s, 1 min, 2 min");

        await select.ChangeAsync(new() { Value = "30" });

        await Assert.That(settings.FollowResumeSeconds).IsEqualTo(30);
    }

    // Without the override, "Night Mode at dusk" would undo the helm's choice.
    [Test]
    public async Task NightModeSwitch_CountsAsAManualChoice()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        ctx.Services.GetRequiredService<NavigationData>().ApplyString("environment.sun", "day");
        var page = ctx.Render<Settings>();

        await page.FindAll(".form-check")
            .Single(row => row.QuerySelector("label")?.TextContent.Trim() == "Night Mode")
            .QuerySelector("input")!.ChangeAsync(new() { Value = true });

        await Assert.That(settings.LastManualNightOverrideSunCluster).IsEqualTo("day");
    }

    [Test]
    public async Task MasterSwitch_TellsOneAlarmOffFromAllOff()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        ctx.Services.AddSingleton<IAlarmRule>(new ShallowAlarmRule());
        ctx.Services.AddSingleton<IAlarmRule>(new WindShiftAlarmRule());
        var page = ctx.Render<Settings>();
        string Label() => page.Find("label[for=alarms-master-switch]").TextContent.Trim();
        await Assert.That(Label()).EndsWith(": on");

        await settings.SetAlarmRuleDisabledAsync(AlarmRuleId.WindShift.PersistedKey()!, disabled: true);
        page.Render();
        await Assert.That(Label()).EndsWith(": some are off");

        await settings.SetAlarmRuleDisabledAsync(AlarmRuleId.Shallow.PersistedKey()!, disabled: true);
        page.Render();
        await Assert.That(Label()).EndsWith(": off");
    }

    [Test]
    public async Task CourseAndHeadingDropdowns_SetTheirOwnSource()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var page = ctx.Render<Settings>();

        await page.Find("#cog-readout-source").ChangeAsync(new() { Value = "magneticSmoothed" });
        await page.Find("#own-cog-vector-source").ChangeAsync(new() { Value = "trueRealtime" });
        await page.Find("#ship-orientation").ChangeAsync(new() { Value = "cogMagnetic" });

        await Assert.That((settings.CogReadoutSource, settings.OwnCogVectorSource, settings.ShipOrientationSource))
            .IsEqualTo(("magneticSmoothed", "trueRealtime", "cogMagnetic"));
    }

    [Test]
    public async Task ANewServerAddress_ShowsTheSignIn_WithoutTheOldPassword()
    {
        const string server = "http://boat.local:3000";
        await using var ctx = new BunitContext();
        AddServices(ctx);
        // Registered anew: here the address follows the settings.
        ctx.Services.AddSingleton<ISignalKBaseUrl>(
            sp => SignalKBaseUrlTests.OnPage("http://static.example/", sp.GetRequiredService<IAppSettings>()));
        var settings = ctx.Services.GetRequiredService<IAppSettings>();
        await settings.SetStandaloneModeAsync(true);
        await settings.SetStandaloneServerUrlAsync(server);
        await settings.SetStoredUsernameAsync("ona");
        await settings.SetRememberPasswordAsync(true);
        await settings.SetStoredPasswordAsync(server, "pwd");
        var tokens = ctx.Services.GetRequiredService<ITokenStore>();
        await tokens.SetAsync(server, "jwt", DateTime.UtcNow.AddHours(1), persist: false);
        var page = ctx.Render<Settings>();
        await page.FindAll("button").Single(b => b.TextContent.Contains("Advanced")).ClickAsync(new());
        await Assert.That(page.Markup).Contains("Signed in as");

        var address = page.Find("#standaloneUrlInput");
        await address.InputAsync(new() { Value = "http://other.local:3000" });
        await address.BlurAsync(new());

        await Assert.That(page.Markup).DoesNotContain("Signed in as");
        await Assert.That(page.Find("#standaloneUsernameInput").GetAttribute("value")).IsEqualTo("ona");
        await Assert.That(page.Find("#standalonePasswordInput").GetAttribute("value") ?? "").IsEqualTo("");
    }

    private static AppSettingsService AddServices(BunitContext ctx)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var storage = new InMemoryKv();
        var settings = new AppSettingsService(storage);
        var s = ctx.Services;
        s.AddLogging();
        s.AddSingleton(TimeProvider.System);
        s.AddSingleton(new HttpClient());
        s.AddSingleton<ISignalKBaseUrl>(ApiTestHelpers.FixedBaseUrl());
        s.AddSingleton<IKeyValueStore>(storage);
        s.AddSingleton<IAppSettings>(settings);
        s.AddSingleton<IUnitPreferences>(ctx.ShowIn(OnaPlotter.Utilities.UnitSystem.NauticalMetric));
        s.AddSingleton<IServerSettings>(settings);
        s.AddSingleton<IToastService>(new FakeToastService());
        s.AddSingleton<IConfirmationService>(new FakeConfirmationService());
        s.AddSingleton<INotificationsApi>(NoopNotificationsApi.Instance);
        s.AddSingleton<IPolarService, PolarService>();
        s.AddSingleton<ITokenStore, TokenStore>();
        s.AddSingleton<IAuthApi, AuthApi>();
        s.AddSingleton<AuthSession>();
        s.AddSingleton<ClientErrorRelay>();
        s.AddSingleton<AppUpdateService>();
        s.AddSingleton<IAlarmManager, AlarmManager>();
        s.AddSingleton<NavigationData>();
        s.AddSingleton<TrackBuffer>();
        s.AddSingleton<AisStore>();
        s.AddSingleton<AtonStore>();
        s.AddSingleton<ServerNotificationStore>();
        s.AddSingleton<RadarStateStore>();
        s.AddSingleton<WeatherForecastStore>();
        s.AddSingleton<SignalkClient>();
        s.AddSingleton<ISignalkClient>(sp => sp.GetRequiredService<SignalkClient>());
        s.AddSingleton<ICollisionAlertSource, CollisionAlertSource>();
        s.AddSingleton<ICourseApi, CourseApi>();
        s.AddSingleton<INavPreferences>(settings);
        return settings;
    }
}
