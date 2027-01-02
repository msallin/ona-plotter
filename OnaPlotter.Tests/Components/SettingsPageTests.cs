using System.Net;
using System.Text;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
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
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>What the helm sets on the Settings page reaches the settings.</summary>
public sealed class SettingsPageTests
{
    [Test]
    public async Task NightMode_FollowsTheSwitch()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var toggle = SwitchNamed(ctx.Render<Settings>(), "Night mode");

        await toggle.ChangeAsync(new() { Value = true });
        await Assert.That(settings.NightMode).IsTrue();

        await toggle.ChangeAsync(new() { Value = false });
        await Assert.That(settings.NightMode).IsFalse();
    }

    [Test]
    public async Task Advanced_SaysWhetherItIsOpen()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();
        await Assert.That(Advanced(page).GetAttribute("aria-expanded")).IsEqualTo("false");

        await OpenAdvanced(page);

        await Assert.That(Advanced(page).GetAttribute("aria-expanded")).IsEqualTo("true");
    }

    [Test]
    public async Task EverySwitch_SetsItsOwnSetting()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var page = ctx.Render<Settings>();
        (string Label, Func<bool> Stored)[] switches =
        [
            ("Big screen mode", () => settings.BigType),
            ("Keep screen awake", () => settings.KeepScreenAwake),
            ("Show keyboard shortcut hints", () => settings.ShowKeyboardHints),
            ("Show autopilot control HUD", () => settings.ShowAutopilotHud),
            ("Show radar control HUD", () => settings.ShowRadarHud),
            ("Show weather forecast card", () => settings.ShowWeatherHud),
            ("Show tide", () => settings.TideVisible),
            ("Expand all HUD panels", () => settings.ExpandAllHud),
            ("Zoom past the chart's detail (upscale)", () => settings.ChartUpscaleEnabled),
            ("Night mode at dusk", () => settings.NightModeAuto),
            ("Distance rings around your boat", () => settings.DistanceRingsEnabled),
            ("Radar range rings", () => settings.RadarRangeRingsEnabled),
            ("Hide weak radar returns", () => settings.RadarClutterFilter),
            ("Use the radar's own bearing (advanced)", () => settings.RadarUseWireBearing),
            ("Server decides when you arrive", () => settings.ServerSideApproachAlarms),
            ("Standalone mode", () => settings.StandaloneMode),
        ];
        await OpenAdvanced(page);

        foreach (var (label, stored) in switches)
        {
            bool before = stored();
            await Assert.That(SwitchNamed(page, label).HasAttribute("checked")).IsEqualTo(before).Because(label);

            await SwitchNamed(page, label).ChangeAsync(new() { Value = !before });

            await Assert.That(stored()).IsEqualTo(!before).Because(label);
            await Assert.That(SwitchNamed(page, label).HasAttribute("checked")).IsEqualTo(!before).Because(label);
        }
    }

    [Test]
    public async Task EveryRadioButton_SetsItsOwnSetting()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var page = ctx.Render<Settings>();
        // In an order in which every tap changes something.
        (string Id, Func<bool> Chosen)[] radios =
        [
            ("theme-light", () => settings.Theme == "light"),
            ("theme-dark", () => settings.Theme == "dark"),
            ("theme-high-contrast", () => settings.Theme == "high-contrast"),
            ("theme-system", () => settings.Theme == "system"),
            ("mode-race", () => settings.SailingMode == "race"),
            ("mode-cruise", () => settings.SailingMode == "cruise"),
            ("vessel-sail", () => settings.OwnVesselType == OnaPlotter.Utilities.Colregs.VesselType.Sail),
            ("vessel-power", () => settings.OwnVesselType == OnaPlotter.Utilities.Colregs.VesselType.Power),
            ("hdg-mag", () => settings.PreferMagneticHeading),
            ("hdg-true", () => !settings.PreferMagneticHeading),
        ];

        foreach (var (id, chosen) in radios)
        {
            await page.Find("#" + id).ChangeAsync(new() { Value = "on" });

            await Assert.That(chosen()).IsTrue().Because(id);
            await Assert.That(page.Find("#" + id).HasAttribute("checked")).IsTrue().Because(id);
        }
    }

    [Test]
    [Arguments("0", "0 = off")]
    [Arguments("1", "1 = 2x")]
    [Arguments("2", "2 = 4x (recommended)")]
    [Arguments("5", "5 = 32x")]
    public async Task TheUpscaleLevel_SaysHowFarItEnlarges(string level, string text)
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();

        await page.Find("#chart-upscale-levels").ChangeAsync(new() { Value = level });

        await Assert.That(page.Find("#chart-upscale-levels").ParentElement!.QuerySelector("small")!.TextContent.Trim())
            .IsEqualTo(text);
    }

    [Test]
    public async Task TheWelcomeCard_IsShownAgainOnTheMap()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();

        await Button(page, "Show welcome card again on the Chart page").ClickAsync(new());

        await Assert.That(ctx.Services.GetRequiredService<NavigationManager>().Uri).EndsWith("/map?welcome=1");
    }

    [Test]
    public async Task TheTideCheck_SaysWhereTheLowsComeFrom_AsSoonAsThatChanges()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var now = TestClock.FixedUtcNow;
        ctx.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
        var data = ctx.Services.GetRequiredService<NavigationData>();
        var client = ctx.Services.GetRequiredService<SignalkClient>();
        data.Apply(SkPaths.Environment.Tide.HeightNow, 1.2);
        data.Apply(SkPaths.Environment.Tide.HeightLow, 0.3);
        data.ApplyString(SkPaths.Environment.Tide.TimeLow, now.AddHours(3).ToString("o"));
        data.Apply(SkPaths.Environment.Tide.StationDistance, 45_000);
        var page = ctx.Render<Settings>();
        string Check() => page.Find(".anchor-tide-check").TextContent;
        int high = 1;
        void Delta() => client.ProcessMessage($$"""
            {"context":"vessels.self","updates":[{"values":[{"path":"environment.tide.heightHigh","value":{{++high}}}]}]}
            """);
        await Assert.That(Check()).Contains("Next low only (no tides resource");
        await Assert.That(page.Find(".tide-station-far").TextContent).Contains("Station over");

        int renders = page.RenderCount;
        await page.InvokeAsync(Delta);
        await Assert.That(page.RenderCount).IsEqualTo(renders);

        // A forecast in another datum, a metre off the published low.
        data.ApplyTideForecast(Forecast(1.3));
        await page.InvokeAsync(Delta);
        await Assert.That(Check()).Contains("doesn't match the published tide");

        data.ApplyTideForecast(Forecast(0.3));
        await page.InvokeAsync(Delta);
        await Assert.That(Check()).Contains("Lowest low over 24 h from the tides resource");

        TideForecast Forecast(double level) =>
            new("MLLW", "Station", [new TideExtreme(now.AddHours(3), level, IsLow: true)]);
    }

    [Test]
    public async Task WithoutTideData_ThereIsNoTideCheck()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();

        await Assert.That(page.Find(".anchor-tide-check").TextContent.Trim()).IsEqualTo("");
    }

    // Set on another plotter between the render and the tap: nothing was chosen.
    [Test]
    public async Task NightModeSwitch_ThatChangesNothing_IsNoManualChoice()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        ctx.Services.GetRequiredService<NavigationData>().ApplyString("environment.sun", "day");
        var page = ctx.Render<Settings>();
        await page.InvokeAsync(() => settings.SetNightModeAsync(true));

        await SwitchNamed(page, "Night mode").ChangeAsync(new() { Value = true });

        await Assert.That(settings.LastManualNightOverrideSunCluster).IsNull();
    }

    // What a screen reader calls it, and what a tap on the text reaches.
    [Test]
    public async Task NightModeSwitches_AreNamedByTheirLabels()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();

        foreach (var name in new[] { "Night mode", "Night mode at dusk" })
            await Assert.That(SwitchNamed(page, name).GetAttribute("role")).IsEqualTo("switch");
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

    // Without the override, "Night mode at dusk" would undo the helm's choice.
    [Test]
    public async Task NightModeSwitch_CountsAsAManualChoice()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        ctx.Services.GetRequiredService<NavigationData>().ApplyString("environment.sun", "day");
        var page = ctx.Render<Settings>();

        await SwitchNamed(page, "Night mode").ChangeAsync(new() { Value = true });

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
    public async Task MasterAndRuleSwitches_FollowEachOther()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        ctx.Services.AddSingleton<IAlarmRule>(new ShallowAlarmRule());
        ctx.Services.AddSingleton<IAlarmRule>(new WindShiftAlarmRule());
        var page = ctx.Render<Settings>();
        bool IsOn(string id) => page.Find(id).HasAttribute("checked");
        const string shallow = "#alarm-rule-toggle-SHALLOW";

        await page.Find("#alarms-master-switch").ChangeAsync(new() { Value = false });

        await Assert.That(IsOn(shallow)).IsFalse();
        await Assert.That(IsOn("#alarms-master-switch")).IsFalse();

        await page.Find(shallow).ChangeAsync(new() { Value = true });

        await Assert.That(IsOn(shallow)).IsTrue();
        await Assert.That(page.Find("label[for=alarms-master-switch]").TextContent.Trim()).EndsWith(": some are off");
        await Assert.That(settings.DisabledAlarmRules).DoesNotContain("SHALLOW");

        await page.Find("#alarms-master-switch").ChangeAsync(new() { Value = true });

        await Assert.That(settings.DisabledAlarmRules).IsEmpty();
    }

    // The top bar and "Night mode at dusk" change it while the page is open.
    [Test]
    public async Task NightModeSetElsewhere_MovesTheSwitch_AndOneTapSetsItBack()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var page = ctx.Render<Settings>();
        AngleSharp.Dom.IElement Switch() => SwitchNamed(page, "Night mode");

        await page.InvokeAsync(() => settings.SetNightModeAsync(true));
        await Assert.That(Switch().HasAttribute("checked")).IsTrue();

        await Switch().ChangeAsync(new() { Value = false });

        await Assert.That(settings.NightMode).IsFalse();
    }

    [Test]
    public async Task EveryDropdownOfASource_SetsItsOwnSetting()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var page = ctx.Render<Settings>();

        await page.Find("#cog-readout-source").ChangeAsync(new() { Value = "magneticSmoothed" });
        await page.Find("#own-cog-vector-source").ChangeAsync(new() { Value = "trueRealtime" });
        await page.Find("#ship-orientation").ChangeAsync(new() { Value = "cogMagnetic" });
        await page.Find("#position-format").ChangeAsync(new() { Value = "dms" });

        await Assert.That((settings.CogReadoutSource, settings.OwnCogVectorSource, settings.ShipOrientationSource))
            .IsEqualTo(("magneticSmoothed", "trueRealtime", "cogMagnetic"));
        await Assert.That(settings.PositionFormat).IsEqualTo(OnaPlotter.Utilities.CoordinateFormat.Dms);
        await Assert.That(page.Find("#position-format").GetAttribute("value")).IsEqualTo("dms");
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
        await OpenAdvanced(page);
        await Assert.That(page.Markup).Contains("Signed in as");

        var address = page.Find("#standaloneUrlInput");
        await address.InputAsync(new() { Value = "http://other.local:3000" });
        await address.BlurAsync(new());

        await Assert.That(page.Markup).DoesNotContain("Signed in as");
        await Assert.That(page.Find("#standaloneUsernameInput").GetAttribute("value")).IsEqualTo("ona");
        await Assert.That(page.Find("#standalonePasswordInput").GetAttribute("value") ?? "").IsEqualTo("");
    }

    // FixedUtcNow is 2025-01-01 12:00 UTC.
    [Test]
    [Arguments(47 * 60 + 30, "in 47 min")]
    [Arguments(45, "in 1 min")]
    [Arguments(3 * 24 * 3600, "2025-01-04 12:00 UTC")]
    [Arguments(-1, null)]
    [Arguments(null, "never")]
    public async Task TheSignIn_TellsWhenTheTokenExpires(int? secondsLeft, string? text)
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        ctx.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestClock.FixedUtcNow));
        await ctx.Services.GetRequiredService<IAppSettings>().SetStandaloneModeAsync(true);
        await ctx.Services.GetRequiredService<ITokenStore>().SetAsync(
            ctx.Services.GetRequiredService<ISignalKBaseUrl>().BaseUrl, "jwt",
            secondsLeft is { } left ? TestClock.FixedUtcNow.AddSeconds(left) : DateTime.MaxValue, persist: false);
        var page = ctx.Render<Settings>();
        await OpenAdvanced(page);

        var expires = page.FindAll("small").SingleOrDefault(s => s.TextContent.Contains("Token expires"));

        await Assert.That(expires?.QuerySelectorAll("code")[1].TextContent).IsEqualTo(text);
    }

    [Test]
    public async Task EveryLimitWithAUnit_IsShownAndTakenInTheHelms_AndLookingAtThePageStoresNothing()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        await settings.SetCpaSailingAreaAsync(OnaPlotter.Utilities.CpaSailingArea.Custom);
        var stored = ((InMemoryKv)ctx.Services.GetRequiredService<IKeyValueStore>()).Values;
        var before = stored.ToArray();
        var units = (FakeUnitPreferences)ctx.Services.GetRequiredService<IUnitPreferences>();
        units.Set(OnaPlotter.Utilities.UnitSystem.ImperialUs);
        var page = ctx.Render<Settings>();
        (string Id, string Shown, string Unit, Func<double> Stored)[] limits =
        [
            ("depth-alarm", "6.56", "ft", () => settings.DepthAlarmThreshold),
            ("wind-shift-min", "5.75", "mph", () => settings.WindShiftMinTrueWindSpeed),
            ("anchor-tide-margin", "1.64", "ft", () => settings.AnchorTideSafetyMargin),
            ("anchor-auto-margin", "16.4", "ft", () => settings.AnchorAutoRadiusSafetyMargin),
            ("distance-ring-spacing", "0.575", "mi", () => settings.DistanceRingsBaseNm),
            ("arrival-circle-input", "164.04", "ft", () => settings.ArrivalCircleMeters),
            ("cpa-alarm-nm", "0.288", "mi", () => settings.CpaAlarmNm),
            ("cpa-warn-nm", "0.575", "mi", () => settings.CpaWarnNm),
        ];

        foreach (var (id, shown, unit, _) in limits)
        {
            var input = page.Find("#" + id);
            await Assert.That(input.GetAttribute("value")).IsEqualTo(shown).Because(id);
            await Assert.That(input.NextElementSibling!.TextContent.Trim()).StartsWith(unit).Because(id);
            input.Focus();
            input.Change(shown);
            input.Blur();
        }
        units.Set(OnaPlotter.Utilities.UnitSystem.NauticalMetric);
        await Assert.That(stored).IsEquivalentTo(before);

        units.Set(OnaPlotter.Utilities.UnitSystem.ImperialUs);
        foreach (var (id, _, unit, value) in limits)
        {
            // Each to its own setting, 1 ft / 1 mph / 1 mi as it is stored.
            await page.Find("#" + id).ChangeAsync(new() { Value = id == "arrival-circle-input" ? "100" : "1" });
            double expected = id == "arrival-circle-input" ? 30.48 : unit switch
            {
                "ft" => 0.3048,
                "mph" => 0.44704 * 1.94384,
                _ => 1609.344 / 1852,
            };
            await Assert.That(value()).IsEqualTo(expected).Within(1e-9).Because(id);
        }
    }

    [Test]
    public async Task EveryNumberField_SetsItsOwnSetting_AndNeverPastItsLimit()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        await settings.SetCpaSailingAreaAsync(OnaPlotter.Utilities.CpaSailingArea.Custom);
        await settings.SetDistanceRingsEnabledAsync(true);
        var page = ctx.Render<Settings>();
        (string Id, string Typed, string Shown, Func<double> Stored)[] fields =
        [
            ("deadman-day", "500", "120", () => settings.DeadmanTimeoutMinutes),
            ("deadman-night", "20", "20", () => settings.DeadmanNightMinutes),
            ("wind-shift-angle", "900", "90", () => settings.WindShiftAlarmThreshold),
            ("wind-shift-angle", "3", "5", () => settings.WindShiftAlarmThreshold),
            ("wind-shift-lookback", "90", "30", () => settings.WindShiftLookbackMinutes),
            ("snooze-duration", "0", "1", () => settings.SnoozeDurationMinutes),
            ("anchor-incomplete-minutes", "7.6", "8", () => settings.AnchorIncompleteAlarmMinutes),
            ("anchor-tide-horizon", "500", "168", () => settings.AnchorTideHorizonHours),
            ("chart-upscale-levels", "99", "5", () => settings.ChartUpscaleLevels),
            ("own-cog-vector", "30", "30", () => settings.OwnCogVectorMinutes),
            ("ais-cog-vector", "90", "60", () => settings.AisCogVectorMinutes),
            ("ais-inactive", "20", "20", () => settings.AisInactiveMinutes),
            // Never below "Fade after".
            ("ais-remove", "5", "20", () => settings.AisRemoveMinutes),
            ("distance-rings-count", "12", "8", () => settings.DistanceRingsCount),
            ("radar-range-rings-count", "2", "2", () => settings.RadarRangeRingsCount),
            ("radar-bearing-correction", "-200", "-180", () => settings.RadarBearingCorrectionDeg),
            ("cpa-alarm-min", "500", "240", () => settings.TcpaAlarmMin),
            ("cpa-warn-min", "500", "240", () => settings.TcpaWarnMin),
        ];

        foreach (var (id, typed, shown, stored) in fields)
        {
            await page.Find("#" + id).ChangeAsync(new() { Value = typed });

            await Assert.That(page.Find("#" + id).GetAttribute("value")).IsEqualTo(shown).Because(id);
            await Assert.That(stored()).IsEqualTo(double.Parse(shown, System.Globalization.CultureInfo.InvariantCulture))
                .Because(id);
        }
    }

    [Test]
    public async Task AMistypedServerAddress_KeepsTheSavedOne_AndStaysToBeCorrected()
    {
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        await settings.SetStandaloneModeAsync(true);
        await settings.SetStandaloneServerUrlAsync("http://boat.local:3000");
        var page = ctx.Render<Settings>();
        await OpenAdvanced(page);
        await page.Find("#standaloneUrlInput").InputAsync(new() { Value = "boat local" });
        await page.Find("#standaloneUrlInput").BlurAsync(new());

        await Assert.That(settings.StandaloneServerUrl).IsEqualTo("http://boat.local:3000");
        await Assert.That(page.Find("#standaloneUrlInput").GetAttribute("value")).IsEqualTo("boat local");
        await Assert.That(page.FindAll(".invalid-feedback")).IsNotEmpty();

        await page.Find("#standaloneUrlInput").InputAsync(new() { Value = "" });
        await page.Find("#standaloneUrlInput").BlurAsync(new());

        await Assert.That(settings.StandaloneServerUrl).IsEqualTo("");
    }

    private const string PolarCsv = "TWA,6,8\n45,4.0,5.0\n90,5.0,6.0";

    [Test]
    public async Task AStoredPolar_IsShownWhenThePageOpens()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var store = new SlowKv();
        ctx.Services.AddSingleton<IKeyValueStore>(store);
        var page = ctx.Render<Settings>();

        store.Polar.SetResult(PolarCsv);

        await page.WaitForAssertionAsync(async () =>
            await Assert.That(page.Find(".polar-status-ok").TextContent).Contains("2 TWA rows"));
    }

    [Test]
    public async Task ARefusedPolarFile_SaysWhy_AndThatTheLoadedOneIsKept()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();
        var upload = page.FindComponent<InputFile>();
        upload.UploadFiles(InputFileContent.CreateFromText(PolarCsv, "good.csv"));
        await page.WaitForAssertionAsync(async () => await Assert.That(page.FindAll(".polar-status-ok")).IsNotEmpty());

        upload.UploadFiles(InputFileContent.CreateFromText("TWA,6,8\nx,y,z", "bad.csv"));

        await page.WaitForAssertionAsync(async () =>
            await Assert.That(page.Find(".polar-status-error").TextContent).Contains("Line 2, column 1"));
        await Assert.That(page.Find(".polar-status-error").TextContent).Contains("The loaded polar is kept");
        await Assert.That(page.Find(".polar-status-ok").TextContent).Contains("2 TWA rows");
    }

    [Test]
    public async Task APolarThatCannotBeRemoved_StaysAndIsReported()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var toasts = new FakeToastService();
        ctx.Services.AddSingleton<IToastService>(toasts);
        var store = new SlowKv();
        store.Polar.SetResult(PolarCsv);
        ctx.Services.AddSingleton<IKeyValueStore>(store);
        var page = ctx.Render<Settings>();
        await page.WaitForAssertionAsync(async () => await Assert.That(page.FindAll(".polar-status-ok")).IsNotEmpty());

        await page.FindAll("button").Single(b => b.TextContent.Contains("Remove polar")).ClickAsync(new());

        await Assert.That(page.FindAll(".polar-status-ok")).IsNotEmpty();
        await Assert.That(toasts.Shown.Select(t => t.Message)).Contains("Remove polar failed");
    }

    [Test]
    public async Task ClearStoredTiles_AsksFirst_AndTellsWhetherItWorked()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var toasts = new FakeToastService();
        ctx.Services.AddSingleton<IToastService>(toasts);
        var question = new FakeConfirmationService { AutoConfirm = false };
        ctx.Services.AddSingleton<IConfirmationService>(question);
        var worker = ctx.JSInterop.SetupModule(AppUpdateService.ModulePath);
        worker.Setup<bool>("isControlled").SetResult(true);
        var cleared = worker.Setup<bool>("clearTiles");
        cleared.SetResult(true);
        var page = ctx.Render<Settings>();
        await Assert.That(ClearTilesButton(page)).IsNull();

        // The page shows it once the app knows its worker.
        await ctx.Services.GetRequiredService<AppUpdateService>().StartAsync();
        await ClearTilesButton(page)!.ClickAsync(new());
        await Assert.That(cleared.Invocations).IsEmpty();

        question.AutoConfirm = true;
        await ClearTilesButton(page)!.ClickAsync(new());
        cleared.SetResult(false);
        await ClearTilesButton(page)!.ClickAsync(new());

        await Assert.That(cleared.Invocations.Count).IsEqualTo(2);
        await Assert.That(string.Join(" ", toasts.Shown.Select(t => t.Level))).IsEqualTo("Success Error");
        await Assert.That(toasts.Shown[0].Message).Contains("after a reload");
    }

    [Test]
    public async Task ClearStoredTiles_IsNotOffered_WithoutAWorkerThatKeepsThem()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var worker = ctx.JSInterop.SetupModule(AppUpdateService.ModulePath);
        worker.Setup<bool>("watchForUpdate", _ => true).SetResult(true);
        worker.Setup<bool>("isControlled").SetResult(false);
        var page = ctx.Render<Settings>();

        await ctx.Services.GetRequiredService<AppUpdateService>().StartAsync();

        await Assert.That(ClearTilesButton(page)).IsNull();
    }

    // White lines and labels would vanish on the light themes and dazzle at night.
    [Test]
    public async Task ThePolarsGrid_IsDrawnInTheThemesInk()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();

        page.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText(PolarCsv, "good.csv"));

        await page.WaitForAssertionAsync(async () =>
            await Assert.That(page.Find(".polar-plot svg").InnerHtml).Contains("currentColor"));
        await Assert.That(page.Find(".polar-plot svg").InnerHtml).DoesNotContain("255,255,255");
    }

    [Test]
    public async Task ARemovedPolar_TakesItsDiagramWithIt()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();
        page.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText(PolarCsv, "good.csv"));
        await page.WaitForAssertionAsync(async () => await Assert.That(page.FindAll(".polar-plot polyline").Count).IsEqualTo(4));

        await page.FindAll("button").Single(b => b.TextContent.Contains("Remove polar")).ClickAsync(new());

        await Assert.That(page.FindAll(".polar-plot")).IsEmpty();
        await Assert.That(page.FindAll(".polar-status-ok")).IsEmpty();
    }

    // A stray tap must not discard a polar that took work to prepare.
    [Test]
    public async Task ADeclinedRemoval_KeepsThePolar()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        ctx.Services.AddSingleton<IConfirmationService>(new FakeConfirmationService { AutoConfirm = false });
        var page = ctx.Render<Settings>();
        page.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText(PolarCsv, "good.csv"));
        await page.WaitForAssertionAsync(async () => await Assert.That(page.FindAll(".polar-status-ok")).IsNotEmpty());

        await Button(page, "Remove polar").ClickAsync(new());

        await Assert.That(page.FindAll(".polar-status-ok")).IsNotEmpty();
    }

    [Test]
    public async Task TheOpenedPolarHelp_StaysOpenWhenThePageDrawsAgain()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var page = ctx.Render<Settings>();
        var card = page.FindComponent<OnaPlotter.Components.Settings.PolarCard>();
        AngleSharp.Dom.IElement Help() => card.Find("details");
        await Assert.That(Help().HasAttribute("open")).IsFalse();

        await Help().TriggerEventAsync("ontoggle", EventArgs.Empty);
        card.Render();

        await Assert.That(Help().HasAttribute("open")).IsTrue();
    }

    [Test]
    public async Task SigningInAndOut_GoesThroughTheServer()
    {
        const string server = "http://boat.local:3000";
        await using var ctx = new BunitContext();
        var settings = AddServices(ctx);
        var toasts = new FakeToastService();
        ctx.Services.AddSingleton<IToastService>(toasts);
        var status = HttpStatusCode.Unauthorized;
        ctx.Services.AddSingleton(ApiTestHelpers.MockClient(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent("""{"token":"jwt","timeToLive":3600}""", Encoding.UTF8, "application/json"),
        }));
        await settings.SetStandaloneModeAsync(true);
        await settings.SetStandaloneServerUrlAsync(server);
        var page = ctx.Render<Settings>();
        await OpenAdvanced(page);
        await page.Find("#standaloneUsernameInput").InputAsync(new() { Value = "ona" });
        await page.Find("#standalonePasswordInput").InputAsync(new() { Value = "pwd" });

        await page.Find("#standalonePasswordInput").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        await Assert.That(page.Find(".alert-warning").TextContent).Contains("Sign-in failed");

        status = HttpStatusCode.OK;
        await Button(page, "Sign in").ClickAsync(new());
        await Assert.That(page.Markup).Contains("Signed in as");

        await Button(page, "Sign out").ClickAsync(new());
        await Assert.That(page.Find("#standalonePasswordInput").GetAttribute("value") ?? "").IsEqualTo("");
        await Assert.That(string.Join(" ", toasts.Shown.Select(t => t.Level))).IsEqualTo("Success Info");
    }

    [Test]
    public async Task TheSelfTests_TellWhatBecameOfThem()
    {
        await using var ctx = new BunitContext();
        AddServices(ctx);
        var toasts = new FakeToastService();
        ctx.Services.AddSingleton<IToastService>(toasts);
        var page = ctx.Render<Settings>();
        await OpenAdvanced(page);

        await Button(page, "Send test log").ClickAsync(new());
        ctx.JSInterop.SetupVoid("__onaErrorRelay.report", _ => true).SetException(new JSException("gone"));
        await Button(page, "Send test log").ClickAsync(new());
        await Button(page, "Send test notification").ClickAsync(new());

        await Assert.That(string.Join(" ", toasts.Shown.Select(t => t.Level))).IsEqualTo("Success Error Success");
    }

    private static AngleSharp.Dom.IElement Advanced(IRenderedComponent<Settings> page) =>
        page.FindAll("button").Single(b => b.TextContent.Contains("Advanced"));

    private static Task OpenAdvanced(IRenderedComponent<Settings> page) => Advanced(page).ClickAsync(new());

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<Settings> page, string text) =>
        page.FindAll("button").Single(b => b.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement? ClearTilesButton(IRenderedComponent<Settings> page) =>
        page.FindAll("button").SingleOrDefault(b => b.TextContent.Trim() == "Clear stored chart tiles");

    /// <summary>Answers for the polar when the test says, and can't remove it.</summary>
    private sealed class SlowKv : InMemoryKv
    {
        public TaskCompletionSource<string?> Polar { get; } = new();

        public override Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            key == SettingKeys.Polar ? Polar.Task : base.GetAsync(key, ct);

        public override Task RemoveAsync(string key, CancellationToken ct = default) =>
            throw new JSException("SecurityError");
    }

    private static AngleSharp.Dom.IElement SwitchNamed(IRenderedComponent<Settings> page, string name) =>
        page.Find("#" + page.FindAll("label").Single(l => l.TextContent.Trim() == name).GetAttribute("for"));

    private static AppSettingsService AddServices(BunitContext ctx)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var storage = new InMemoryKv();
        var settings = SettingsServiceFactory.Create(storage);
        var s = ctx.Services;
        s.AddLogging();
        s.AddSingleton<TimeProvider>(TestClock.New());
        s.AddSingleton(new HttpClient());
        s.AddSingleton<ISignalKBaseUrl>(ApiTestHelpers.FixedBaseUrl());
        s.AddSingleton<IKeyValueStore>(storage);
        s.AddSingleton<IAppSettings>(settings);
        s.AddSingleton<IUnitPreferences>(ctx.ShowIn(OnaPlotter.Utilities.UnitSystem.NauticalMetric));
        s.AddSingleton<IServerSettings>(settings);
        s.AddSingleton<OnaPlotter.Services.Settings.IMapDisplaySettings>(settings);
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
