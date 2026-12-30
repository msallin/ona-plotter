using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class AppSettingsServiceTests
{
    [Test]
    public async Task SeveralAlarmRules_AreSwitchedWithOneSaveAndOneEvent()
    {
        var kv = new RecordingKv();
        var svc = SettingsServiceFactory.Create(kv);
        int events = 0;
        svc.OnSettingsChanged += () => events++;

        await svc.SetAlarmRulesDisabledAsync([" shallow ", "CPA", ""], disabled: true);

        await Assert.That(svc.DisabledAlarmRules).IsEquivalentTo(new HashSet<string> { "SHALLOW", "CPA" });
        await Assert.That((kv.Writes.Count, events)).IsEqualTo((1, 1));

        await svc.SetAlarmRulesDisabledAsync(["CPA", "SHALLOW"], disabled: true);
        await svc.SetAlarmRulesDisabledAsync([], disabled: false);

        await Assert.That((kv.Writes.Count, events)).IsEqualTo((1, 1));
    }

    [Test]
    public async Task Defaults_WhenStorageEmpty()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();

        await Assert.That(svc.NightMode).IsFalse();
        await Assert.That(svc.MapOrientation).IsEqualTo("north");
        await Assert.That(svc.FollowBoat).IsTrue();
        await Assert.That(svc.LaylinesVisible).IsFalse();
        // Defaults favour fewer false positives (2 m depth, 30 deg
        // wind shift). Tests pin the
        // current contract so an accidental mismatch between the
        // declared field default and the InitializeAsync fallback
        // surfaces here.
        await Assert.That(svc.DepthAlarmThreshold).IsEqualTo(2.0);
        // CPA defaults: the Coastal sailing area (alarm 0.25 nm / 6 min,
        // warning 0.5 nm / 12 min), warning silent.
        await Assert.That(svc.CpaSailingArea).IsEqualTo(OnaPlotter.Utilities.CpaSailingArea.Coastal);
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(0.25);
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(6.0);
        await Assert.That(svc.CpaWarnNm).IsEqualTo(0.5);
        await Assert.That(svc.TcpaWarnMin).IsEqualTo(12.0);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(OnaPlotter.Utilities.CpaZones.Coastal);
        await Assert.That(svc.CpaWarnAudible).IsFalse();
        await Assert.That(svc.WindShiftAlarmThreshold).IsEqualTo(30.0);
    }

    [Test]
    public async Task EachListedTrackChoice_SurvivesAStoreAndALoad()
    {
        var kv = new InMemoryKv();
        var writer = SettingsServiceFactory.Create(kv);
        foreach (var (duration, _) in TrackChoices.Durations)
        {
            await writer.SetServerTrackDurationAsync(duration);
            var reader = SettingsServiceFactory.Create(kv);
            await reader.InitializeAsync();
            await Assert.That(reader.ServerTrackDuration).IsEqualTo(duration);
        }
        foreach (var (resolution, _) in TrackChoices.Resolutions)
        {
            await writer.SetServerTrackResolutionAsync(resolution);
            var reader = SettingsServiceFactory.Create(kv);
            await reader.InitializeAsync();
            await Assert.That(reader.ServerTrackResolution).IsEqualTo(resolution);
        }
    }

    [Test]
    public async Task AnUnknownTrackChoice_BecomesTheDefault()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.ServerTrackDuration, "2d");
        await kv.SetAsync(SettingKeys.ServerTrackResolution, "2m");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That((svc.ServerTrackDuration, svc.ServerTrackResolution))
            .IsEqualTo((SettingDefaults.ServerTrackDuration, SettingDefaults.ServerTrackResolution));
    }

    [Test]
    public async Task LoadsPersistedValues()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.NightMode, "true");
        await kv.SetAsync(SettingKeys.MapOrientation, "course");
        await kv.SetAsync(SettingKeys.DepthAlarmThreshold, "5.5");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.NightMode).IsTrue();
        await Assert.That(svc.MapOrientation).IsEqualTo("course");
        await Assert.That(svc.DepthAlarmThreshold).IsEqualTo(5.5);
    }

    [Test]
    public async Task ThePassword_IsKeptForItsServerOnly()
    {
        var kv = new InMemoryKv();
        var before = SettingsServiceFactory.Create(kv);
        await before.InitializeAsync();
        await before.SetStoredPasswordAsync("http://boat.local:3000", "pass  word ");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.StoredPasswordFor("http://boat.local:3000")).IsEqualTo("pass  word ");
        await Assert.That(svc.StoredPasswordFor("http://boat.local:300")).IsEqualTo("");
        await Assert.That(svc.StoredPasswordFor("http://other.local:3000")).IsEqualTo("");

        await svc.SetRememberPasswordAsync(false);
        await Assert.That(svc.StoredPasswordFor("http://boat.local:3000")).IsEqualTo("");
        await Assert.That(kv.Values[SettingKeys.StandalonePassword]).IsEqualTo("");
    }

    // Stored by a build that kept no server with it: whose it is, nobody knows.
    [Test]
    public async Task APasswordWithoutItsServer_IsForgotten()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.RememberPassword, "true");
        await kv.SetAsync("standalonePassword.v1", "pwd");
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(kv.Values.Values).DoesNotContain("pwd");
        await Assert.That(svc.RememberPassword).IsTrue();
    }

    [Test]
    public async Task InitializeAsync_FiresOnSettingsChangedOnce()
    {
        // DI singletons that construct BEFORE InitializeAsync runs
        // (SignalKBaseUrl is the canonical example) subscribe to
        // OnSettingsChanged and re-evaluate their cached state when it
        // fires. Without a fan-out at the end of init, a stored
        // StandaloneMode + StandaloneServerUrl never reaches the WS
        // pipeline on startup - the helm has to toggle the switch to
        // force a Set*Async fan-out before the URL takes effect.
        var kv = new InMemoryKv();
        await kv.SetAsync("standaloneMode.v1", "true");
        await kv.SetAsync("standaloneServerUrl.v1", "http://openplotter.local:3000");
        var svc = SettingsServiceFactory.Create(kv);
        int fired = 0;
        svc.OnSettingsChanged += () => fired++;

        await svc.InitializeAsync();

        await Assert.That(fired).IsEqualTo(1);
        await Assert.That(svc.StandaloneMode).IsTrue();
        await Assert.That(svc.StandaloneServerUrl).IsEqualTo("http://openplotter.local:3000");
    }

    [Test]
    public async Task InitializeAsync_SecondCallDoesNotRefire()
    {
        // The double-init guard short-circuits the second call entirely;
        // a second fan-out would surprise subscribers that paid the
        // first-load cost and don't expect a second pass on a no-op.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        int fired = 0;
        svc.OnSettingsChanged += () => fired++;

        await svc.InitializeAsync();

        await Assert.That(fired).IsEqualTo(0);
    }

    [Test]
    public async Task SetPersists()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetNightModeAsync(true);
        await svc.SetDepthAlarmThresholdAsync(4.2);

        await Assert.That(await kv.GetAsync(SettingKeys.NightMode)).IsEqualTo("true");
        await Assert.That(await kv.GetAsync(SettingKeys.DepthAlarmThreshold)).IsEqualTo("4.2");
    }

    // === Rain radar opacity ===
    // Pinned because the rain radar layer and the slider both clamp to [0.05,
    // 0.95]. If the floor/ceiling drifts here, the slider could offer a value
    // the layer does not draw. Ladder of boundary cases follows the same
    // shape every other "double with clamp + invariant culture persistence"
    // setting on this service covers (CpaAlarmNm etc).

    [Test]
    public async Task RainRadarOpacity_DefaultsTo0_5()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.RainRadarOpacity).IsEqualTo(0.5);
    }

    [Test]
    public async Task RadarBearingCorrection_DefaultZero_RoundTripsAndClampsAtBothEnds()
    {
        // Helm-side trim that adds on top of the radar's installation
        // bearingAlignment. Default 0 (no correction). Persistence must
        // round-trip in invariant culture (a de-CH / fr-FR helm typing
        // "5,5" still stores "5.5"). Clamped to -180..180 so a runaway
        // value can't half-spin the picture - the canvas paints from
        // a paint index modulo n anyway, but pinning the clamp here
        // catches a future drift in the setter.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.RadarBearingCorrectionDeg).IsEqualTo(0.0);

        await svc.SetRadarBearingCorrectionDegAsync(5.5);
        await Assert.That(svc.RadarBearingCorrectionDeg).IsEqualTo(5.5);
        await Assert.That(await kv.GetAsync("radarBearingCorrection.v1")).IsEqualTo("5.5");

        await svc.SetRadarBearingCorrectionDegAsync(720);
        await Assert.That(svc.RadarBearingCorrectionDeg).IsEqualTo(180.0);

        await svc.SetRadarBearingCorrectionDegAsync(-720);
        await Assert.That(svc.RadarBearingCorrectionDeg).IsEqualTo(-180.0);
    }

    [Test]
    [Arguments(0.0, 0.05, "0.05")]
    [Arguments(1.5, 0.95, "0.95")]
    public async Task SetRainRadarOpacity_ClampsAndStores(double set, double clamped, string stored)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetRainRadarOpacityAsync(set);
        await Assert.That(svc.RainRadarOpacity).IsEqualTo(clamped);
        await Assert.That(await kv.GetAsync("weatherOverlayOpacity.v1")).IsEqualTo(stored);
    }

    [Test]
    public async Task SetRainRadarOpacity_InRange_KeepsValue_AndFires()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetRainRadarOpacityAsync(0.7);
        await Assert.That(svc.RainRadarOpacity).IsEqualTo(0.7);
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SetRainRadarOpacity_PersistsInvariantCulture()
    {
        // Same invariant-culture pin every other double setter on this
        // service has - a de-CH / fr-FR helm flipping the slider must
        // store "0.7", not "0,7".
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetRainRadarOpacityAsync(0.7);
        await Assert.That(await kv.GetAsync("weatherOverlayOpacity.v1")).IsEqualTo("0.7");
    }

    [Test]
    public async Task RainRadarOpacity_GarbageStored_FallsBackToDefault()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync("weatherOverlayOpacity.v1", "banana");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.RainRadarOpacity).IsEqualTo(0.5);
    }

    [Test]
    public async Task InvariantCultureOnDoubles()
    {
        // Ensures persisted doubles use '.' regardless of OS locale.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetCpaAlarmNmAsync(0.75);

        var stored = await kv.GetAsync("cpaAlarmNm.v1");
        await Assert.That(stored).IsEqualTo("0.75");
    }

    [Test]
    public async Task LoadDouble_AcceptsInvariantDot_RegardlessOfStoredFormat()
    {
        // Pin the LOAD direction (the SetCpaAlarmNmAsync test above
        // already pins the SAVE direction). The loader uses
        // InvariantCulture: a "12,5" (de-CH / fr-FR) falls back to the
        // default rather than parse the comma as a thousands separator
        // and produce a nonsense threshold.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.CpaSailingArea, "custom");
        await kv.SetAsync(SettingKeys.CpaAlarmNm, "0.42");                  // canonical
        await kv.SetAsync(SettingKeys.TcpaAlarmMin, "12,5");               // comma locale
        await kv.SetAsync(SettingKeys.WindShiftAlarmThreshold, "garbage"); // corrupt

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.CpaAlarmNm).IsEqualTo(0.42);
        // Comma-formatted value rejected -> default applied
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(6.0);
        // Garbage rejected -> default applied
        await Assert.That(svc.WindShiftAlarmThreshold).IsEqualTo(30.0);
    }

    [Test]
    public async Task OnSettingsChanged_Fires()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        int calls = 0;
        svc.OnSettingsChanged += () => calls++;

        await svc.SetNightModeAsync(true);
        await svc.SetDepthAlarmThresholdAsync(6);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task EnabledCharts_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetEnabledChartsAsync(["OSM", "OpenSeaMap", "chart_x"]);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();

        await Assert.That(svc2.EnabledChartIds.Count).IsEqualTo(3);
        await Assert.That(svc2.EnabledChartIds.Contains("OpenSeaMap")).IsTrue();
        await Assert.That(svc2.EnabledChartIds.Contains("chart_x")).IsTrue();
    }

    // Builds up to v0.15 listed the vector base map by a switch and kept a
    // choice of it quietly while the switch was off.
    [Test]
    [Arguments("true", true, true)]
    [Arguments("true", false, false)]
    [Arguments("false", true, false)]
    [Arguments("false", false, false)]
    [Arguments(null, true, false)]
    [Arguments(null, false, false)]
    public async Task An_Older_Builds_Vector_Base_Map_Stays_Only_Where_It_Was_Drawn(string? oldSwitch, bool chosen, bool drawn)
    {
        var kv = new InMemoryKv();
        await SaveAsOlderBuildAsync(kv, oldSwitch, chosen);

        // The update, and a start after it.
        for (int start = 0; start < 2; start++)
        {
            var svc = await LoadAsync(kv);
            await Assert.That(svc.EnabledChartIds).IsEquivalentTo(drawn ? new[] { "osm", "osm-vector" } : ["osm"]);
            await Assert.That(svc.QuickBarChartIds.Contains("osm-vector")).IsEqualTo(oldSwitch == "true");
            await Assert.That(svc.ChartOrder).IsEquivalentTo(["osm-vector", "osm"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }
        // An older build finds its switch as it was.
        await Assert.That(await kv.GetAsync(SettingKeys.VectorBaseSwitch)).IsEqualTo(oldSwitch);
    }

    [Test]
    [Arguments("true", true)]
    [Arguments("true", false)]
    [Arguments("false", true)]
    [Arguments("false", false)]
    [Arguments(null, true)]
    [Arguments(null, false)]
    public async Task The_Vector_Base_Map_Chosen_Now_Stays_Through_An_Older_Build_Until_Switched_Off_There(string? oldSwitch, bool chosen)
    {
        var kv = new InMemoryKv();
        await SaveAsOlderBuildAsync(kv, oldSwitch, chosen);
        var svc = await LoadAsync(kv);
        await svc.SetEnabledChartsAsync(["osm", "osm-vector"]);
        await svc.SetQuickBarChartsAsync(["osm", "osm-vector"]);

        await Assert.That((await LoadAsync(kv)).EnabledChartIds).Contains("osm-vector");
        // An older build draws it too.
        await Assert.That(await kv.GetAsync(SettingKeys.VectorBaseSwitch)).IsEqualTo("true");

        // There its switch goes off, the choice stays saved, and Ona is updated again.
        await kv.SetAsync(SettingKeys.VectorBaseSwitch, "false");
        var updated = await LoadAsync(kv);
        await Assert.That(updated.EnabledChartIds).IsEquivalentTo(["osm"]);
        await Assert.That(updated.QuickBarChartIds).IsEquivalentTo(["osm"]);
    }

    private static async Task SaveAsOlderBuildAsync(InMemoryKv kv, string? oldSwitch, bool chosen)
    {
        if (oldSwitch is not null) await kv.SetAsync(SettingKeys.VectorBaseSwitch, oldSwitch);
        await kv.SetAsync(SettingKeys.EnabledChartIds, chosen ? "osm\nosm-vector" : "osm");
        // Its chip stays when the map is switched off by it.
        await kv.SetAsync(SettingKeys.QuickBarChartIds, "osm\nosm-vector");
        await kv.SetAsync(SettingKeys.ChartOrder, "osm-vector\nosm");
    }

    private static async Task<AppSettingsService> LoadAsync(InMemoryKv kv)
    {
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        return svc;
    }

    [Test]
    public async Task EnabledCharts_Empty_LoadsEmpty()
    {
        // Empty stored value should not produce a single empty-string element.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.EnabledChartIds.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Theme_DefaultsToSystem()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.Theme).IsEqualTo("system");
    }

    [Test]
    public async Task Theme_RoundTrips()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetThemeAsync("light");

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.Theme).IsEqualTo("light");
    }

    [Test]
    public async Task Theme_GarbageFallsBackToSystem()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.Theme, "banana");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.Theme).IsEqualTo("system");
    }

    [Test]
    public async Task WindShiftLookback_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetWindShiftLookbackMinutesAsync(2);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.WindShiftLookbackMinutes).IsEqualTo(2);
    }

    [Test]
    public async Task TcpaAlarmMin_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetTcpaAlarmMinAsync(15);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.TcpaAlarmMin).IsEqualTo(15);
    }

    [Test]
    public async Task AnchorChainLength_RoundTrip_AndClampsNegativeToZero()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        // Default is 0 ("not entered").
        await Assert.That(svc.AnchorChainLengthMeters).IsEqualTo(0.0);

        await svc.SetAnchorChainLengthMetersAsync(45);
        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.AnchorChainLengthMeters).IsEqualTo(45.0);

        // Negative input clamps to 0 (a length can't be negative, and
        // it must not feed a NaN into the chain-projection sqrt).
        await svc2.SetAnchorChainLengthMetersAsync(-10);
        await Assert.That(svc2.AnchorChainLengthMeters).IsEqualTo(0.0);
    }

    [Test]
    public async Task EnabledRoutes_Overwrite()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetEnabledRoutesAsync(["a", "b"]);
        await svc.SetEnabledRoutesAsync(["c"]);

        await Assert.That(svc.EnabledRouteIds.Count).IsEqualTo(1);
        await Assert.That(svc.EnabledRouteIds.Contains("c")).IsTrue();
    }

    [Test]
    public async Task ConcurrentInitialize_RunsOnce()
    {
        // Race condition test: many pages call InitializeAsync simultaneously.
        var kv = new RecordingKv();
        var svc = SettingsServiceFactory.Create(kv);

        var tasks = Enumerable.Range(0, 20).Select(_ => svc.InitializeAsync()).ToArray();
        await Task.WhenAll(tasks);

        // Each key should have been read exactly once, not 20 times.
        await Assert.That(kv.Reads.Count(k => k == SettingKeys.NightMode)).IsEqualTo(1);
    }

    // === Marine POI categories ===

    [Test]
    public async Task MarinePoi_NoneIsEnabledAtFirst()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.EnabledMarinePois).IsEmpty();
    }

    [Test]
    public async Task MarinePoi_EveryCategory_IsReadBackAfterAReload()
    {
        foreach (var category in Enum.GetValues<MarinePoiCategory>())
        {
            var kv = new InMemoryKv();
            var svc = SettingsServiceFactory.Create(kv);
            await svc.InitializeAsync();
            await svc.SetMarinePoiAsync(category, true);

            var reloaded = SettingsServiceFactory.Create(kv);
            await reloaded.InitializeAsync();

            await Assert.That(reloaded.EnabledMarinePois).IsEquivalentTo([category]).Because(category.ToString());
        }
    }

    // Whoever keeps the set compares references (IMarinePoiSettings).
    [Test]
    public async Task MarinePoi_TheSetIsReplacedAtAChange_AndKeptOtherwise()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        var none = svc.EnabledMarinePois;

        await svc.SetMarinePoiAsync(MarinePoiCategory.Fuel, true);
        var fuel = svc.EnabledMarinePois;
        await svc.SetMarinePoiAsync(MarinePoiCategory.Fuel, true);

        await Assert.That(none).IsEmpty();
        await Assert.That(fuel).IsEquivalentTo([MarinePoiCategory.Fuel]);
        await Assert.That(svc.EnabledMarinePois).IsSameReferenceAs(fuel);
        await svc.SetMarinePoiAsync(MarinePoiCategory.Fuel, false);
        await Assert.That(svc.EnabledMarinePois).IsEmpty();
        await Assert.That(fuel.Count).IsEqualTo(1);
    }

    // --- Stored values are held to the same range as the setters ------------

    [Test]
    [Arguments("999", 60.0)]
    [Arguments("0", 1.0)]
    [Arguments("-5", 1.0)]
    [Arguments("NaN", 10.0)]
    [Arguments("25", 25.0)]
    public async Task CogVectorMinutes_StoredOutOfRange_LoadClamped(string stored, double expected)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.OwnCogVectorMinutes, stored);
        await kv.SetAsync(SettingKeys.AisCogVectorMinutes, stored);
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.OwnCogVectorMinutes).IsEqualTo(expected);
        await Assert.That(svc.AisCogVectorMinutes).IsEqualTo(expected);
    }

    [Test]
    [Arguments("500", 120)]
    [Arguments("0", 1)]
    [Arguments("-3", 1)]
    [Arguments("15", 15)]
    [Arguments("2.9", 2)]
    public async Task SnoozeDuration_StoredOutOfRange_LoadClamped(string stored, int expected)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.SnoozeDurationMinutes, stored);
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(expected);
    }

    [Test]
    public async Task NonNegativeSettings_StoredNegative_LoadAsZero()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.WindShiftMinTrueWindSpeed, "-4");
        await kv.SetAsync(SettingKeys.AnchorAutoRadiusSafetyMargin, "-1");
        await kv.SetAsync(SettingKeys.AnchorChainLengthMeters, "-20");
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.WindShiftMinTrueWindSpeed).IsEqualTo(0.0);
        await Assert.That(svc.AnchorAutoRadiusSafetyMargin).IsEqualTo(0.0);
        await Assert.That(svc.AnchorChainLengthMeters).IsEqualTo(0.0);
    }

    [Test]
    public async Task RainRadarOpacity_StoredOutOfRange_LoadClampedToTheSliderRange()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.RainRadarOpacity, "12.5");
        var high = SettingsServiceFactory.Create(kv);
        await high.InitializeAsync();

        await kv.SetAsync(SettingKeys.RainRadarOpacity, "-1");
        var low = SettingsServiceFactory.Create(kv);
        await low.InitializeAsync();

        await Assert.That(high.RainRadarOpacity).IsEqualTo(OnaPlotter.Utilities.RainRadarOpacity.MaxFraction);
        await Assert.That(low.RainRadarOpacity).IsEqualTo(OnaPlotter.Utilities.RainRadarOpacity.MinFraction);
    }

    [Test]
    public async Task DistanceAndRangeRings_StoredNonFinite_LoadAsUsableValues()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.DistanceRingsBaseNm, "NaN");
        await kv.SetAsync(SettingKeys.DistanceRingsCount, "NaN");
        await kv.SetAsync(SettingKeys.RadarRangeRingsCount, "NaN");
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(4);
        await Assert.That(svc.RadarRangeRingsCount).IsEqualTo(4);
    }

    // --- Sailing mode ----------------------------------------------

    [Test]
    public async Task SailingMode_DefaultsToCruise()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.SailingMode).IsEqualTo("cruise");
    }

    [Test]
    [Arguments("cruise")]
    [Arguments("race")]
    public async Task SailingMode_RoundTripsKnownValues(string mode)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetSailingModeAsync(mode);
        await Assert.That(await kv.GetAsync(SettingKeys.SailingMode)).IsEqualTo(mode);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.SailingMode).IsEqualTo(mode);
    }

    [Test]
    [Arguments("Race")]        // wrong case
    [Arguments("CRUISE")]
    [Arguments("fishing")]     // valid nautical concept, not in our enum
    [Arguments("")]
    [Arguments("  ")]
    [Arguments("'; drop table --")] // absurd but cheap insurance
    public async Task SailingMode_RejectsUnknownValues_FallsBackToCruise(string input)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetSailingModeAsync(input);

        await Assert.That(svc.SailingMode).IsEqualTo("cruise");
    }

    [Test]
    public async Task SailingMode_MalformedStoredValue_FallsBackToCruise()
    {
        // Storage was poked with a bad value (corrupted localStorage,
        // an older build's enum, a manual edit). Loading it must not
        // throw and must pick a safe default.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.SailingMode, "supersail3000");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.SailingMode).IsEqualTo("cruise");
    }

    [Test]
    public async Task ChartOrder_RoundTrip_Preserves_Order()
    {
        // Unlike EnabledChartIds (HashSet; order is not meaningful),
        // ChartOrder is an ordered list because the user explicitly
        // asked for a specific draw stack. Reload has to preserve it.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetChartOrderAsync(["base", "seamap", "harbour"]);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();

        await Assert.That(svc2.ChartOrder.Count).IsEqualTo(3);
        await Assert.That(svc2.ChartOrder[0]).IsEqualTo("base");
        await Assert.That(svc2.ChartOrder[1]).IsEqualTo("seamap");
        await Assert.That(svc2.ChartOrder[2]).IsEqualTo("harbour");
    }

    [Test]
    public async Task ChartOrder_Dedupes_And_Drops_Empty()
    {
        // Defensive: a reorder path with duplicates or a stray empty id
        // would otherwise persist garbage. Dedupe on write so reload is
        // deterministic.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();

        await svc.SetChartOrderAsync(["a", "b", "a", "", "c", "b"]);

        await Assert.That(svc.ChartOrder.Count).IsEqualTo(3);
        await Assert.That(svc.ChartOrder[0]).IsEqualTo("a");
        await Assert.That(svc.ChartOrder[1]).IsEqualTo("b");
        await Assert.That(svc.ChartOrder[2]).IsEqualTo("c");
    }

    [Test]
    public async Task ChartOrder_Empty_By_Default()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.ChartOrder.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ChartOrder_Append_Does_Not_Wipe_Existing()
    {
        // Guards against reorder silently failing:
        //   Settings.ChartOrder.Append(x) returns an IEnumerable<string>
        //   that references _chartOrder. If SetChartOrderAsync
        //   .Clear()s _chartOrder before iterating, the enumerator
        //   sees an empty source and yields only the newly-appended id.
        //   Net effect: every ToggleChart(true) resets ChartOrder to
        //   just the last-toggled chart, then subsequent reorders
        //   can't find neighbouring ids and the swap silently fails.
        // This test passes Settings.ChartOrder.Append(x) straight to
        // SetChartOrderAsync - exactly the pattern Map.ToggleChart
        // uses - and asserts the accumulated list is preserved.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();

        await svc.SetChartOrderAsync(["a"]);
        await svc.SetChartOrderAsync(svc.ChartOrder.Append("b"));
        await svc.SetChartOrderAsync(svc.ChartOrder.Append("c"));

        await Assert.That(svc.ChartOrder.Count).IsEqualTo(3);
        await Assert.That(svc.ChartOrder[0]).IsEqualTo("a");
        await Assert.That(svc.ChartOrder[1]).IsEqualTo("b");
        await Assert.That(svc.ChartOrder[2]).IsEqualTo("c");
    }

    [Test]
    public async Task SetEnabledCharts_Append_Does_Not_Wipe_Existing()
    {
        // Same aliasing footgun applies to HashSet-backed setters.
        // Defensive materialise is in place; this test pins it.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();

        await svc.SetEnabledChartsAsync(["a"]);
        await svc.SetEnabledChartsAsync(svc.EnabledChartIds.Append("b"));

        await Assert.That(svc.EnabledChartIds.Count).IsEqualTo(2);
        await Assert.That(svc.EnabledChartIds.Contains("a")).IsTrue();
        await Assert.That(svc.EnabledChartIds.Contains("b")).IsTrue();
    }

    [Test]
    public async Task Safety_Switches_Are_On_By_Default()
    {
        // A plotter that goes to sleep in the middle of a watch, or an approach
        // nobody watches: both are switched off by choice only.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.KeepScreenAwake).IsTrue();
        await Assert.That(svc.ServerSideApproachAlarms).IsTrue();
    }

    [Test]
    public async Task KeepScreenAwake_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetKeepScreenAwakeAsync(false);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.KeepScreenAwake).IsFalse();
    }

    // --- MapView persistence ------------------------------------------

    [Test]
    public async Task MapView_DefaultsToNull_WhenStorageEmpty()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.MapViewLat).IsNull();
        await Assert.That(svc.MapViewLon).IsNull();
        await Assert.That(svc.MapViewZoom).IsNull();
    }

    [Test]
    public async Task MapView_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetMapViewAsync(47.5231, -122.6402, 14);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.MapViewLat).IsEqualTo(47.5231);
        await Assert.That(svc2.MapViewLon).IsEqualTo(-122.6402);
        await Assert.That(svc2.MapViewZoom).IsEqualTo(14);
    }

    [Test]
    public async Task MapView_SomeTurnsRoundTheWorld_OpensThereAgain()
    {
        var kv = new InMemoryKv();
        await SettingsServiceFactory.Create(kv).SetMapViewAsync(10, 179 + 720, 8);

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That((svc.MapViewLat, svc.MapViewLon)).IsEqualTo((10, 179));
    }

    [Test]
    public async Task MapView_GarbageLogsAndDefaultsNull()
    {
        // Pragmatic policy: a corrupt payload shouldn't crash or block
        // the app; logger prints a warning and the map falls back to
        // its own defaults.
        var kv = new InMemoryKv();
        await kv.SetAsync("mapView.v1", "not-a-tuple");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.MapViewLat).IsNull();
        await Assert.That(svc.MapViewLon).IsNull();
        await Assert.That(svc.MapViewZoom).IsNull();
    }

    [Test]
    public async Task MapView_OutOfRange_DefaultsNull()
    {
        // Latitude clearly outside [-90, 90] -> treat as corrupt.
        var kv = new InMemoryKv();
        await kv.SetAsync("mapView.v1", "999.0|0.0|5");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.MapViewLat).IsNull();
    }

    [Test]
    public async Task MapView_InvariantCulture()
    {
        // Persisted doubles must use '.' separators so a round-trip
        // works on any OS locale.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetMapViewAsync(47.5, -122.25, 12);

        var stored = await kv.GetAsync("mapView.v1");
        await Assert.That(stored).IsEqualTo("47.5|-122.25|12");
    }

    // --- Large-screen first-run Big screen mode ------------------------

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_OnHelmScreenFirstRun_TurnsBigTypeOn()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: true);

        await Assert.That(svc.BigType).IsTrue();
        await Assert.That(await kv.GetAsync("bigType.v1")).IsEqualTo("true");
    }

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_OnOtherScreens_IsNoOp()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: false);

        await Assert.That(svc.BigType).IsFalse();
        await Assert.That(await kv.GetAsync("bigType.v1")).IsNull();
    }

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_RespectsStoredFalse()
    {
        // The helm switched Big screen mode off on the 24" screen; the
        // next visit must not switch it back on.
        var kv = new InMemoryKv();
        await kv.SetAsync("bigType.v1", "false");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: true);

        await Assert.That(svc.BigType).IsFalse();
    }

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_AfterToggleInSession_IsNoOp()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetBigTypeAsync(false);

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: true);

        await Assert.That(svc.BigType).IsFalse();
    }

    // --- Mobile first-run sidebar default ----------------------------

    [Test]
    public async Task ApplyMobileFirstRunDefaults_OnPhoneFirstRun_CollapsesAndPersists()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsTrue();
        await Assert.That(await kv.GetAsync("sidebarCollapsed.v1")).IsEqualTo("true");
    }

    [Test]
    public async Task ApplyMobileFirstRunDefaults_OnDesktopFirstRun_LeavesExpanded()
    {
        // Same fresh-init flow but collapseRail=false: should be a no-op so
        // the desktop user lands in the expanded rail.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: false);

        await Assert.That(svc.SidebarCollapsed).IsFalse();
        await Assert.That(await kv.GetAsync("sidebarCollapsed.v1")).IsNull();
    }

    [Test]
    public async Task ApplyMobileFirstRunDefaults_RespectsExplicitFalse()
    {
        // Helm has previously expanded the rail on phone (stored false).
        // The mobile auto-default must not flip it back to collapsed -
        // explicit user choice wins.
        var kv = new InMemoryKv();
        await kv.SetAsync("sidebarCollapsed.v1", "false");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsFalse();
        await Assert.That(await kv.GetAsync("sidebarCollapsed.v1")).IsEqualTo("false");
    }

    [Test]
    public async Task ApplyMobileFirstRunDefaults_RespectsExplicitTrue()
    {
        // Symmetric counterpart: stored true stays true regardless of
        // viewport hint.
        var kv = new InMemoryKv();
        await kv.SetAsync("sidebarCollapsed.v1", "true");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: false);

        await Assert.That(svc.SidebarCollapsed).IsTrue();
        await Assert.That(await kv.GetAsync("sidebarCollapsed.v1")).IsEqualTo("true");
    }

    [Test]
    public async Task ApplyMobileFirstRunDefaults_IsIdempotent()
    {
        // Calling twice on phone width must not re-fire OnSettingsChanged
        // or re-write the same value - the second call sees the
        // explicit flag now true and bails out.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);
        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsTrue();
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SetSidebarCollapsed_StampsExplicit_BlocksLaterMobileDefault()
    {
        // User toggled the rail manually (explicit). A later
        // ApplyMobileFirstRunDefaults must not overwrite it, even
        // though the stored value happens to match what the auto-
        // default would set.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetSidebarCollapsedAsync(false);
        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsFalse();
    }

    // --- QuickBarChartIds: independent of EnabledChartIds ---

    [Test]
    public async Task QuickBarChartIds_PresentKey_LoadsAsIs_EvenIfDifferentFromEnabled()
    {
        // The quick bar is independent of the enabled charts.
        // A user who removed a chart from the quick bar but kept it
        // enabled overall must see that choice respected on next load.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "OSM\nOpenSeaMap\nCustomChart");
        await kv.SetAsync("quickBarChartIds.v1", "OSM");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.QuickBarChartIds.Count).IsEqualTo(1);
        await Assert.That(svc.QuickBarChartIds.Contains("OSM")).IsTrue();
    }

    [Test]
    public async Task QuickBarChartIds_PresentEmptyKey_StaysEmpty()
    {
        // Boundary: a user who explicitly cleared the quick bar
        // persists an empty value, which loads as empty.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "OSM\nOpenSeaMap");
        await kv.SetAsync("quickBarChartIds.v1", "");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.QuickBarChartIds.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SetQuickBarChartsAsync_RoundTrip_AndFiresOnSettingsChanged()
    {
        // The quick-bar setter is on the OnSettingsChanged hot path
        // because the toolbar live-updates when the helm toggles a
        // chart's quick-bar membership. Pin both the persistence and
        // the event so a later refactor doesn't silently remove the
        // event hook (which is what made the toolbar stop updating
        // when the quick-bar set changes).
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetQuickBarChartsAsync(["A", "B", "C"]);

        await Assert.That(svc.QuickBarChartIds.Count).IsEqualTo(3);
        await Assert.That(fires).IsEqualTo(1);

        // Reload: persisted set comes back unchanged.
        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.QuickBarChartIds.Count).IsEqualTo(3);
    }

    [Test]
    public async Task SetQuickBarChartsAsync_Append_DoesNotWipeExisting()
    {
        // Same aliasing footgun as ChartOrder / EnabledCharts: the
        // setter must materialise the input before clearing the
        // backing collection. A caller passing
        //   svc.SetQuickBarChartsAsync(svc.QuickBarChartIds.Append("x"))
        // must end up with the existing entries plus x, not just x.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await svc.SetQuickBarChartsAsync(["a"]);
        await svc.SetQuickBarChartsAsync(svc.QuickBarChartIds.Append("b"));
        await Assert.That(svc.QuickBarChartIds.Count).IsEqualTo(2);
    }

    // --- Round-trip + persistence: the rest of the boolean / scalar setters ---
    // These are individually tiny but each touches a setter+reload
    // pair that wasn't exercised before. Grouping them keeps the
    // file readable. The use case being protected: a future setter
    // that forgets to call Save() or OnSettingsChanged would surface
    // here (no persistence) or fail the per-test event count.

    [Test]
    public async Task SetWindHeroMode_RoundTripsAndFires()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetWindHeroModeAsync(WindReference.True);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.WindHeroMode).IsEqualTo(WindReference.True);
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    [Arguments("true", WindReference.True)]
    [Arguments("apparent", WindReference.Apparent)]
    [Arguments("relative", WindReference.Apparent)]
    public async Task WindHeroMode_IsReadFromItsStoredText(string stored, WindReference reference)
    {
        var kv = new InMemoryKv();
        kv.Values[SettingKeys.WindHeroMode] = stored;
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.WindHeroMode).IsEqualTo(reference);
    }

    [Test]
    public async Task SetMapOrientation_RoundTrips_AndFires()
    {
        // MapOrientation steers the rotation of the chart canvas; the
        // event fire matters because the renderer subscribes and
        // re-projects on every change.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetMapOrientationAsync("course");

        await Assert.That(svc.MapOrientation).IsEqualTo("course");
        await Assert.That(await kv.GetAsync(SettingKeys.MapOrientation)).IsEqualTo("course");
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SetFollowBoat_AndLaylinesVisible_RoundTrip()
    {
        // Pair test for two persistence-only setters (no event fire by
        // design - both are observed via @bind in their consuming
        // pages, not via OnSettingsChanged).
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetFollowBoatAsync(false);
        await svc.SetLaylinesVisibleAsync(true);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.FollowBoat).IsFalse();
        await Assert.That(svc2.LaylinesVisible).IsTrue();
    }

    [Test]
    public async Task SetAtonsVisible_RoundTrips_AndFires()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetAtonsVisibleAsync(false);

        await Assert.That(svc.AtonsVisible).IsFalse();
        await Assert.That(fires).IsEqualTo(1);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.AtonsVisible).IsFalse();
    }

    [Test]
    public async Task SetHarborMode_NotPersisted_FreshLoadResets()
    {
        // Documented invariant: Harbor mode is in-memory only because
        // a forgotten Harbor mode silently riding into open water
        // would silence collision alarms on the next session. Pin it
        // so a "make Harbor mode persistent like everything else"
        // refactor breaks here loudly, prompting the auditor to
        // re-justify the change.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetHarborModeAsync(true);
        await Assert.That(svc.HarborMode).IsTrue();
        await Assert.That(await kv.GetAsync("harborMode")).IsNull();
        await Assert.That(await kv.GetAsync("harborMode.v1")).IsNull();

        // Fresh load -> back to default false.
        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.HarborMode).IsFalse();
    }

    [Test]
    public async Task SetHarborMode_Unchanged_DoesNotFire()
    {
        // Idempotency on the no-op path: setting Harbor mode to its
        // current value must not fire OnSettingsChanged. Without the
        // early-return guard, every NoOp tap would cascade through
        // every settings subscriber for nothing.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetHarborModeAsync(false);   // already default
        await Assert.That(fires).IsEqualTo(0);

        await svc.SetHarborModeAsync(true);
        await Assert.That(fires).IsEqualTo(1);

        // Setting again to the same value - no second fire.
        await svc.SetHarborModeAsync(true);
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SetSnoozeDurationMinutes_ClampsInputs()
    {
        // The setter clamps to [1, 120]. Zero would snooze forever;
        // a runaway high value (negative cosmic-ray flip on a wire)
        // would silence an alarm for days after a reload.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        // Below floor.
        await svc.SetSnoozeDurationMinutesAsync(0);
        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(1);
        await svc.SetSnoozeDurationMinutesAsync(-5);
        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(1);

        // Above ceiling.
        await svc.SetSnoozeDurationMinutesAsync(9999);
        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(120);

        // Inside the band - accepted as-is.
        await svc.SetSnoozeDurationMinutesAsync(15);
        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(15);
    }

    [Test]
    public async Task SetDeadmanTimeoutAndNight_RoundTrip()
    {
        // Both deadman knobs are persisted independently. Day-only and
        // night-only configurations need to come back unchanged so a
        // helm who set "0 day, 15 night" doesn't see one of them flip
        // to a default after a reload.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetDeadmanTimeoutMinutesAsync(0);
        await svc.SetDeadmanNightMinutesAsync(20);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.DeadmanTimeoutMinutes).IsEqualTo(0);
        await Assert.That(svc2.DeadmanNightMinutes).IsEqualTo(20);
    }

    [Test]
    public async Task AnchorIncompleteAlarmMinutes_DefaultsTo5_RoundTrips_AndClamps()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.AnchorIncompleteAlarmMinutes).IsEqualTo(5);

        await svc.SetAnchorIncompleteAlarmMinutesAsync(8);
        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.AnchorIncompleteAlarmMinutes).IsEqualTo(8);

        await svc2.SetAnchorIncompleteAlarmMinutesAsync(0);
        await Assert.That(svc2.AnchorIncompleteAlarmMinutes).IsEqualTo(1);
        await svc2.SetAnchorIncompleteAlarmMinutesAsync(500);
        await Assert.That(svc2.AnchorIncompleteAlarmMinutes).IsEqualTo(60);
        await svc2.SetAnchorIncompleteAlarmMinutesAsync(double.NaN);
        await Assert.That(svc2.AnchorIncompleteAlarmMinutes).IsEqualTo(5);
    }

    // --- ServerSideApproachAlarms -------------------------------------
    //
    // Default ON; the SK course-provider plugin is the single source of
    // truth for arrival cues so two plotters on the same server agree
    // with the autopilot. A helm who DID toggle it off (because the
    // server isn't running the course-provider, or they want the
    // OnaPlotter-specific banner cadence) MUST get their override back
    // after a reload - otherwise every restart silently drops them
    // back into server-side mode mid-passage.

    [Test]
    public async Task ServerSideApproachAlarms_RoundTrips_OffAndBackOn()
    {
        // Both directions of the toggle persist. The off->on round
        // trip matters specifically: a helm who flipped off and later
        // wants the server-side cue back must see it stick across a
        // reload, not silently revert to whichever direction the
        // refactor of the day "forgot" to write.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetServerSideApproachAlarmsAsync(false);
        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.ServerSideApproachAlarms).IsFalse();

        await svc2.SetServerSideApproachAlarmsAsync(true);
        var svc3 = SettingsServiceFactory.Create(kv);
        await svc3.InitializeAsync();
        await Assert.That(svc3.ServerSideApproachAlarms).IsTrue();
    }

    [Test]
    public async Task ServerSideApproachAlarms_PersistsUnderVersionedKey()
    {
        // Pin the exact KV key so a future migration / rename can't
        // silently drop helm overrides. The .v1 suffix follows the
        // convention every other persisted bool uses on this service
        // (keepScreenAwake.v1, showAutopilotHud.v1, ...). Drift here
        // means a working helm override gets ignored on next boot.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetServerSideApproachAlarmsAsync(false);

        await Assert.That(await kv.GetAsync("serverSideApproachAlarms.v1"))
            .IsEqualTo("false");
    }

    // --- UseServerCollisionAlerts ----------------------------------------

    [Test]
    public async Task UseServerCollisionAlerts_DefaultsTrue_RoundTrips_UnderVersionedKey()
    {
        // Default on: one alarm per boat, the plugin's thresholds on every
        // plotter. A helm who turns it off must get that back after reload.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.UseServerCollisionAlerts).IsTrue();

        await svc.SetUseServerCollisionAlertsAsync(false);
        await Assert.That(await kv.GetAsync("useServerCollisionAlerts.v1")).IsEqualTo("false");
        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.UseServerCollisionAlerts).IsFalse();

        await svc2.SetUseServerCollisionAlertsAsync(true);
        var svc3 = SettingsServiceFactory.Create(kv);
        await svc3.InitializeAsync();
        await Assert.That(svc3.UseServerCollisionAlerts).IsTrue();
    }

    [Test]
    public async Task PreferMagneticHeadingAndCourse_RoundTrip()
    {
        // Compass / GPS preferences feed back into NavigationData.
        // Two independent toggles to round-trip, both starting false.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetPreferMagneticHeadingAsync(true);
        await svc.SetCogReadoutSourceAsync("magneticSmoothed");

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.PreferMagneticHeading).IsTrue();
        await Assert.That(svc2.PreferMagneticCourse).IsTrue();
    }

    [Test]
    public async Task AutoAdvanceWaypoints_DefaultsTrue_RoundTrips()
    {
        // Auto-advance default ON: the documented chartplotter UX is
        // "on a leg crossing, jump to the next waypoint". A regression
        // that flipped the default would silently remove the helm's
        // expected behaviour.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.AutoAdvanceWaypoints).IsTrue();

        var kv = new InMemoryKv();
        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await svc2.SetAutoAdvanceWaypointsAsync(false);

        var svc3 = SettingsServiceFactory.Create(kv);
        await svc3.InitializeAsync();
        await Assert.That(svc3.AutoAdvanceWaypoints).IsFalse();
    }

    [Test]
    public async Task PositionFormat_Is_The_Charts_By_Default_And_Is_Kept()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.PositionFormat).IsEqualTo(CoordinateFormat.Ddm);

        await svc.SetPositionFormatAsync(CoordinateFormat.Dms);

        var next = SettingsServiceFactory.Create(kv);
        await next.InitializeAsync();
        await Assert.That(next.PositionFormat).IsEqualTo(CoordinateFormat.Dms);
    }

    [Test]
    [Arguments("power", Colregs.VesselType.Power)]
    [Arguments("sail", Colregs.VesselType.Sail)]
    [Arguments("hovercraft", Colregs.VesselType.Sail)]
    public async Task OwnVesselType_Is_Read_From_Its_Stored_Text(string stored, Colregs.VesselType expected)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.OwnVesselType, stored);
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.OwnVesselType).IsEqualTo(expected);
    }

    [Test]
    [Arguments(ChartThemeChoice.SameAsApp, "app")]
    [Arguments(ChartThemeChoice.Dark, "dark")]
    [Arguments(ChartThemeChoice.Light, "light")]
    [Arguments(ChartThemeChoice.HighContrast, "high-contrast")]
    public async Task ChartTheme_Is_Stored_By_Name_And_Kept(ChartThemeChoice choice, string stored)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartTheme).IsEqualTo(ChartThemeChoice.SameAsApp);

        await svc.SetChartThemeAsync(choice);

        await Assert.That(await kv.GetAsync(SettingKeys.ChartTheme)).IsEqualTo(stored);
        var next = SettingsServiceFactory.Create(kv);
        await next.InitializeAsync();
        await Assert.That(next.ChartTheme).IsEqualTo(choice);
    }

    [Test]
    public async Task ChartTheme_Of_An_Unknown_Text_Is_The_Apps()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.ChartTheme, "sepia");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.ChartTheme).IsEqualTo(ChartThemeChoice.SameAsApp);
    }

    [Test]
    public async Task BigType_ExpandAllHud_ShowKeyboardHints_RoundTrip()
    {
        // Cluster of accessibility / power-user toggles. Each is its
        // own setter; bundle them so a later wire-up regression
        // (e.g. a copy-paste setter using the wrong key string)
        // surfaces as a single test failure.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetBigTypeAsync(true);
        await svc.SetExpandAllHudAsync(true);
        await svc.SetShowKeyboardHintsAsync(true);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.BigType).IsTrue();
        await Assert.That(svc2.ExpandAllHud).IsTrue();
        await Assert.That(svc2.ShowKeyboardHints).IsTrue();
    }

    [Test]
    public async Task ShowAutopilotHud_ShowRadarHud_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetShowAutopilotHudAsync(true);
        await svc.SetShowRadarHudAsync(true);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.ShowAutopilotHud).IsTrue();
        await Assert.That(svc2.ShowRadarHud).IsTrue();
    }

    [Test]
    public async Task SetWindShiftAlarmThreshold_RoundTrips()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetWindShiftAlarmThresholdAsync(20);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.WindShiftAlarmThreshold).IsEqualTo(20);
    }

    [Test]
    public async Task SetAnchorTideSafetyMargin_RoundTrips()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetAnchorTideSafetyMarginAsync(0.75);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.AnchorTideSafetyMargin).IsEqualTo(0.75);
    }

    // --- Storage error handling (LoadString swallow + Save swallow) ---

    // Storage switched off (private browsing) and a tab that is closing.
    public static IEnumerable<Func<Func<Exception>>> StorageFailures()
    {
        yield return () => () => new Microsoft.JSInterop.JSException("storage disabled");
        yield return () => () => new Microsoft.JSInterop.JSDisconnectedException("tab closing");
    }

    [Test]
    [MethodDataSource(nameof(StorageFailures))]
    public async Task StorageThatFails_LeavesDefaults_AndKeepsWhatTheHelmSetsForTheSession(Func<Exception> failure)
    {
        var svc = SettingsServiceFactory.Create(new FailingKv(failure));
        await svc.InitializeAsync();
        await Assert.That(svc.NightMode).IsFalse();
        await Assert.That(svc.DepthAlarmThreshold).IsEqualTo(2.0);

        await svc.SetNightModeAsync(true);

        await Assert.That(svc.NightMode).IsTrue();
    }

    [Test]
    [MethodDataSource(nameof(StorageFailures))]
    public async Task AnOldPasswordThatCannotBeRemoved_DoesNotStopTheStart(Func<Exception> failure)
    {
        var kv = new FailingKv(failure);
        kv.Values[SettingKeys.LegacyStandalonePassword] = "pwd";
        kv.Values[SettingKeys.NightMode] = "true";
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.NightMode).IsTrue();
    }

    [Test]
    public async Task TwoStartsAtOnce_ReadTheStorageOnce()
    {
        var kv = new HeldKv();
        var svc = SettingsServiceFactory.Create(kv);
        int started = 0;
        svc.OnSettingsChanged += () => started++;

        var first = svc.InitializeAsync();
        var second = svc.InitializeAsync();
        kv.Release.SetResult();
        await Task.WhenAll(first, second);

        await Assert.That(kv.Reads).IsEqualTo(1);
        await Assert.That(started).IsEqualTo(1);
    }

    [Test]
    public async Task SwitchedOffAlarms_StayOffAfterAReload()
    {
        var kv = new InMemoryKv();
        await SettingsServiceFactory.Create(kv).SetAlarmRulesDisabledAsync(["SHALLOW", "CPA"], disabled: true);

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.DisabledAlarmRules).IsEquivalentTo(new HashSet<string> { "SHALLOW", "CPA" });
    }

    [Test]
    [Arguments("north|8|5")]
    [Arguments("47|east|5")]
    [Arguments("47|8|near")]
    [Arguments("-91|8|5")]
    [Arguments("47|-541|5")]
    [Arguments("47|541|5")]
    [Arguments("47|8|-1")]
    [Arguments("47|8|26")]
    [Arguments("47|NaN|5")]
    public async Task AStoredViewThatIsNone_IsNotOpened(string stored)
    {
        var kv = new InMemoryKv();
        kv.Values[SettingKeys.MapView] = stored;
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That((svc.MapViewLat, svc.MapViewLon, svc.MapViewZoom))
            .IsEqualTo(((double?)null, (double?)null, (int?)null));
    }

    [Test]
    [Arguments("https://Boat.local/admin", "https://boat.local:443")]
    [Arguments("http://boat.local", "http://boat.local:80")]
    [Arguments(" http://boat.local:3000/ ", "http://boat.local:3000")]
    [Arguments("ftp://boat.local", "")]
    [Arguments("boat local", "")]
    [Arguments("", "")]
    public async Task AServerAddress_IsStoredAsSchemeHostAndPort(string typed, string stored)
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());

        await svc.SetStandaloneServerUrlAsync(typed);

        await Assert.That(svc.StandaloneServerUrl).IsEqualTo(stored);
    }

    [Test]
    public async Task MarkManualNightToggleAsync_PersistsTheSunCluster()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.MarkManualNightToggleAsync(sunCluster: "day");
        await Assert.That(svc.LastManualNightOverrideSunCluster).IsEqualTo("day");

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.LastManualNightOverrideSunCluster).IsEqualTo("day");

        // Cluster transition simulated: clearing the override must
        // null the persisted cluster so a fresh load doesn't reapply
        // a stale suppression.
        await svc2.ClearManualNightOverrideAsync();
        var svc3 = SettingsServiceFactory.Create(kv);
        await svc3.InitializeAsync();
        await Assert.That(svc3.LastManualNightOverrideSunCluster).IsNull();
    }

    // === Chart upscale persistence ===
    // The setter and the Settings input clamp too; these tests cover
    // the LOAD path: a corrupt localStorage entry must collapse into
    // the range, or the chart would compute a broken max zoom.

    [Test]
    public async Task ChartUpscale_DefaultsWhenStorageEmpty()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        // Default master flag ON so a fresh helm gets readable tiles past a
        // chart's native max out of the box (otherwise charts with maxzoom <
        // 18 go blank past it: no tile is requested above a chart's native
        // max).
        await Assert.That(svc.ChartUpscaleEnabled).IsTrue();
        // Default levels = ChartUpscale.DefaultLevels = 2.
        await Assert.That(svc.ChartUpscaleLevels)
            .IsEqualTo(OnaPlotter.Utilities.ChartUpscale.DefaultLevels);
    }

    [Test]
    public async Task ChartUpscale_RoundTrips()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetChartUpscaleEnabledAsync(true);
        await svc.SetChartUpscaleLevelsAsync(3);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.ChartUpscaleEnabled).IsTrue();
        await Assert.That(svc2.ChartUpscaleLevels).IsEqualTo(3);
    }

    [Test]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    [Arguments(true, 2)]
    [Arguments(true, 3)]
    [Arguments(false, 0)]
    [Arguments(false, 2)]
    [Arguments(false, 3)]
    public async Task ChartUpscale_RoundTripMatrix(bool enabled, int levels)
    {
        // Pins every (enabled, levels) pair through Set + reload. A
        // hypothetical "if (value == _current) return early" optimisation
        // in the setters would fail on the case where the helm's first
        // explicit toggle matches the default (true, 2) - write would
        // be skipped, the second instance would read default-true, and
        // a later default flip would silently change the behaviour.
        // Same for the false-side: a helm who explicitly opts out today
        // would silently get re-enabled if the early-return shortcut
        // were ever introduced and the default flipped again.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetChartUpscaleEnabledAsync(enabled);
        await svc.SetChartUpscaleLevelsAsync(levels);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.ChartUpscaleEnabled).IsEqualTo(enabled);
        await Assert.That(svc2.ChartUpscaleLevels).IsEqualTo(levels);
    }

    [Test]
    public async Task SetChartUpscaleEnabledAsync_StorageThrows_KeepsInMemoryStateAndDoesNotCrash()
    {
        // Private-mode / quota-exceeded path. The setter must update
        // the in-memory value (so the layer renders correctly within
        // the session) but swallow the persistence failure. Without
        // this, a fresh user toggling the master flag in private mode
        // would freeze the Settings page on a JSException bubble-up.
        var svc = SettingsServiceFactory.Create(new FailingKv(() => new Microsoft.JSInterop.JSException("storage disabled")));
        await svc.InitializeAsync();

        await svc.SetChartUpscaleEnabledAsync(false);

        await Assert.That(svc.ChartUpscaleEnabled).IsFalse();
    }

    [Test]
    public async Task SetChartUpscaleLevelsAsync_StorageThrows_KeepsInMemoryStateAndDoesNotCrash()
    {
        var svc = SettingsServiceFactory.Create(new FailingKv(() => new Microsoft.JSInterop.JSException("storage disabled")));
        await svc.InitializeAsync();

        await svc.SetChartUpscaleLevelsAsync(3);

        await Assert.That(svc.ChartUpscaleLevels).IsEqualTo(3);
    }

    [Test]
    [Arguments(-5, 0, "0")]
    [Arguments(99, 5, "5")]
    public async Task SetChartUpscaleLevels_ClampsAndStores(int set, int clamped, string stored)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetChartUpscaleLevelsAsync(set);

        await Assert.That(svc.ChartUpscaleLevels).IsEqualTo(clamped);
        await Assert.That(await kv.GetAsync("chartUpscaleLevels.v1")).IsEqualTo(stored);
    }

    [Test]
    // -------------------- pinned-by-cast cases --------------------
    // (these would surface if (int)LoadDouble changed truncation rules)
    [Arguments("-5", 0)]            // below floor -> clamp 0
    [Arguments("-1", 0)]
    [Arguments("0", 0)]
    [Arguments("1", 1)]
    [Arguments("2", 2)]
    [Arguments("3", 3)]
    [Arguments("4", 4)]
    [Arguments("5", 5)]
    [Arguments("6", 5)]             // above ceiling -> clamp 5
    [Arguments("99", 5)]
    [Arguments("2.7", 2)]           // double truncates toward zero
    [Arguments("-2.7", 0)]          // truncation gives -2 then clamp -> 0
    [Arguments("-0.4", 0)]
    // -------------------- pinned-by-clamp cases --------------------
    // Finite, so held to the range.
    [Arguments("1e308", 5)]         // double-overflow region
    [Arguments("-1e308", 0)]
    [Arguments("9999999999999", 5)] // long > int.MaxValue, cast then clamp
    [Arguments("-9999999999999", 0)]
    // No finite number: the default, not 0, which would switch the
    // overzoom off for a helm who has it on.
    [Arguments("NaN", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("Infinity", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("-Infinity", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("banana", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("2,5", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    public async Task ChartUpscaleLevels_StoredValue_LoadsClamped(
        string stored, int expected)
    {
        // Feeds literal localStorage values through the InitializeAsync
        // load path: truncation first, the range's clamp beside it.
        var kv = new InMemoryKv();
        await kv.SetAsync("chartUpscaleLevels.v1", stored);
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartUpscaleLevels).IsEqualTo(expected);
    }

    [Test]
    public async Task SetChartUpscale_FiresOnSettingsChanged()
    {
        // Both setters are on the OnSettingsChanged hot path so the
        // Map page re-evaluates layer options when the helm flips
        // either knob. Without the event the chart would keep
        // rendering with stale upscale levels until the next chart
        // toggle.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetChartUpscaleEnabledAsync(true);
        await svc.SetChartUpscaleLevelsAsync(3);

        await Assert.That(fires).IsEqualTo(2);
    }

    [Test]
    [Arguments("false")]        // the helm opted out
    [Arguments("yes please")]   // free-form garbage
    [Arguments("True")]         // wrong case
    [Arguments("TRUE")]         // shouting case
    [Arguments("1")]            // C-style truthy
    [Arguments("")]             // empty string (distinct from missing key)
    [Arguments(" true")]        // leading whitespace
    [Arguments("true ")]        // trailing whitespace
    [Arguments("yes")]          // i18n / aliasing attempt
    public async Task ChartUpscaleEnabled_NonExactTrueStored_LoadsAsFalse(string stored)
    {
        // Setting.Bool reads false for any stored value that isn't the
        // exact literal "true" (and only falls back to the default
        // when the key is absent). The asymmetry matters because the
        // default is on: corruption-path helms land in upscale-off
        // rather than the default. Pinned across the
        // boundary cases a future "loosen Setting.Bool" change would
        // most plausibly hit - a switch to OrdinalIgnoreCase, a
        // .Trim(), or bool.TryParse - so the asymmetry is visible
        // in tests rather than only in the docstring on
        // ChartUpscaleEnabled.
        var kv = new InMemoryKv();
        await kv.SetAsync("chartUpscaleEnabled.v1", stored);
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartUpscaleEnabled).IsFalse();
    }

    [Test]
    public async Task MarkChartsSeededAsync_PersistsAndReflects()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartsSeeded).IsFalse();

        await svc.MarkChartsSeededAsync();
        await Assert.That(svc.ChartsSeeded).IsTrue();

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.ChartsSeeded).IsTrue();
    }

    [Test]
    public async Task DistanceRings_Defaults_WhenStorageEmpty()
    {
        // Pure visual scaffolding, opt-in: a fresh helm gets a clean
        // chart, not a bullseye. The defaults pair the toggle (off)
        // with sensible spacing + count so flipping it on once is
        // enough to see useful rings.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();

        await Assert.That(svc.DistanceRingsEnabled).IsFalse();
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(4);
    }

    [Test]
    public async Task DistanceRings_RoundTripsPersistedValues()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetDistanceRingsEnabledAsync(true);
        await svc.SetDistanceRingsBaseNmAsync(0.25);
        await svc.SetDistanceRingsCountAsync(6);

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.DistanceRingsEnabled).IsTrue();
        await Assert.That(svc2.DistanceRingsBaseNm).IsEqualTo(0.25);
        await Assert.That(svc2.DistanceRingsCount).IsEqualTo(6);
    }

    [Test]
    public async Task DistanceRingsCount_ClampsToOneEightOnSet()
    {
        // Defence against a UI binding that lets a typed-in 0 / 99 /
        // negative slip past the input's min/max attribute. The
        // setter is the canonical clamp - the input is just a hint.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await svc.SetDistanceRingsCountAsync(0);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(1);
        await svc.SetDistanceRingsCountAsync(-5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(1);
        await svc.SetDistanceRingsCountAsync(42);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(8);
    }

    [Test]
    public async Task DistanceRingsBaseNm_ClampsAndRejectsNonFinite()
    {
        // Out-of-range and non-finite values would either disable
        // the rings via the radius-collapse path (0 / negative) or
        // paint outside any reasonable chart (huge). Pin to the
        // supported band on set so a corrupted bind can't degrade
        // the feature silently.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await svc.SetDistanceRingsBaseNmAsync(0.0);
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.05);
        await svc.SetDistanceRingsBaseNmAsync(-3.0);
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.05);
        await svc.SetDistanceRingsBaseNmAsync(9999.0);
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(50.0);
        await svc.SetDistanceRingsBaseNmAsync(double.NaN);
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
    }

    [Test]
    public async Task DistanceRings_GarbagePersistedFalls_BackToDefaults()
    {
        // localStorage corruption / locale drift on an older build:
        // base stored with a comma, count stored as garbage. Loader
        // must fall back to the declared defaults rather than land
        // on NaN / zero that would silently disable the feature.
        var kv = new InMemoryKv();
        await kv.SetAsync("distanceRingsBaseNm.v1", "0,5");        // comma locale
        await kv.SetAsync("distanceRingsCount.v1", "banana");      // garbage
        await kv.SetAsync("distanceRingsEnabled.v1", "true");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.DistanceRingsEnabled).IsTrue();
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(4);
    }

    /// <summary>Gives what was put in it, and fails at everything else.</summary>
    private sealed class FailingKv(Func<Exception> failure) : InMemoryKv
    {
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Values.TryGetValue(key, out var value) ? Task.FromResult<string?>(value) : throw failure();

        public override Task SetAsync(string key, string value, CancellationToken ct = default) => throw failure();

        public override Task RemoveAsync(string key, CancellationToken ct = default) => throw failure();
    }

    /// <summary>Answers the read of all settings when the test says.</summary>
    private sealed class HeldKv : IKeyValueStore
    {
        public TaskCompletionSource Release { get; } = new();
        public int Reads { get; private set; }

        public async Task<string?[]> GetManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            Reads++;
            await Release.Task;
            return new string?[keys.Count];
        }

        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }
}
