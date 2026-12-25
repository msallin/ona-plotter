using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class AppSettingsServiceTests
{
    [Test]
    public async Task Defaults_WhenStorageEmpty()
    {
        var svc = new AppSettingsService(new InMemoryKv());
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
        await Assert.That(svc.CpaModelNoticePending).IsFalse();
        await Assert.That(svc.WindShiftAlarmThreshold).IsEqualTo(30.0);
    }

    [Test]
    public async Task LoadsPersistedValues()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.NightMode, "true");
        await kv.SetAsync(SettingKeys.MapOrientation, "course");
        await kv.SetAsync(SettingKeys.DepthAlarmThreshold, "5.5");

        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.NightMode).IsTrue();
        await Assert.That(svc.MapOrientation).IsEqualTo("course");
        await Assert.That(svc.DepthAlarmThreshold).IsEqualTo(5.5);
    }

    [Test]
    public async Task UpgradingHelm_KeepsValuesStoredUnderUnversionedKeys()
    {
        // A helm upgrading from a build that persisted these settings
        // without the ".v1" suffix: every tuned value must survive, the
        // legacy keys must be gone, and the values must sit under the new
        // keys so the next boot reads them directly.
        var kv = new InMemoryKv();
        await kv.SetAsync("nightMode", "true");
        await kv.SetAsync("theme", "high-contrast");
        await kv.SetAsync("mapOrientation", "course");
        await kv.SetAsync("followBoat", "false");
        await kv.SetAsync("laylinesVisible", "true");
        await kv.SetAsync("depthAlarmThreshold", "4.5");
        await kv.SetAsync("windShiftAlarmThreshold", "20.0");
        await kv.SetAsync("windShiftLookbackMinutes", "5.0");
        await kv.SetAsync("anchorTideSafetyMargin", "1.25");
        await kv.SetAsync("sailingMode", "race");
        await kv.SetAsync("enabledChartIds", "OSM\nNOAA");
        await kv.SetAsync("enabledRouteIds", "route-a");

        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.NightMode).IsTrue();
        await Assert.That(svc.Theme).IsEqualTo("high-contrast");
        await Assert.That(svc.MapOrientation).IsEqualTo("course");
        await Assert.That(svc.FollowBoat).IsFalse();
        await Assert.That(svc.LaylinesVisible).IsTrue();
        await Assert.That(svc.DepthAlarmThreshold).IsEqualTo(4.5);
        await Assert.That(svc.WindShiftAlarmThreshold).IsEqualTo(20.0);
        await Assert.That(svc.WindShiftLookbackMinutes).IsEqualTo(5.0);
        await Assert.That(svc.AnchorTideSafetyMargin).IsEqualTo(1.25);
        await Assert.That(svc.SailingMode).IsEqualTo("race");
        await Assert.That(svc.EnabledChartIds.OrderBy(x => x)).IsEquivalentTo(new[] { "NOAA", "OSM" });
        await Assert.That(svc.EnabledRouteIds).IsEquivalentTo(new[] { "route-a" });

        foreach (var (legacy, current) in SettingKeys.Renamed)
        {
            await Assert.That(await kv.GetAsync(legacy)).IsNull();
            await Assert.That(await kv.GetAsync(current)).IsNotNull();
        }

        // Second boot reads the migrated keys only.
        var again = new AppSettingsService(kv);
        await again.InitializeAsync();
        await Assert.That(again.DepthAlarmThreshold).IsEqualTo(4.5);
        await Assert.That(again.SailingMode).IsEqualTo("race");
    }

    [Test]
    public async Task ThePassword_IsKeptForItsServerOnly()
    {
        var kv = new InMemoryKv();
        var before = new AppSettingsService(kv);
        await before.InitializeAsync();
        await before.SetStoredPasswordAsync("http://boat.local:3000", "pass  word ");

        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);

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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetNightModeAsync(true);
        await svc.SetDepthAlarmThresholdAsync(4.2);

        await Assert.That(await kv.GetAsync(SettingKeys.NightMode)).IsEqualTo("true");
        await Assert.That(await kv.GetAsync(SettingKeys.DepthAlarmThreshold)).IsEqualTo("4.2");
    }

    // === Weather overlay opacity ===
    // Pinned because the weather layer and the slider both clamp to [0.05,
    // 0.95]. If the floor/ceiling drifts here, the slider could offer a value
    // the layer does not draw. Ladder of boundary cases follows the same
    // shape every other "double with clamp + invariant culture persistence"
    // setting on this service covers (CpaAlarmNm etc).

    [Test]
    public async Task WeatherOverlayOpacity_DefaultsTo0_5()
    {
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.WeatherOverlayOpacity).IsEqualTo(0.5);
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
        var svc = new AppSettingsService(kv);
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
    public async Task SetWeatherOverlayOpacity_ClampsAndStores(double set, double clamped, string stored)
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetWeatherOverlayOpacityAsync(set);
        await Assert.That(svc.WeatherOverlayOpacity).IsEqualTo(clamped);
        await Assert.That(await kv.GetAsync("weatherOverlayOpacity.v1")).IsEqualTo(stored);
    }

    [Test]
    public async Task SetWeatherOverlayOpacity_InRange_KeepsValue_AndFires()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetWeatherOverlayOpacityAsync(0.7);
        await Assert.That(svc.WeatherOverlayOpacity).IsEqualTo(0.7);
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SetWeatherOverlayOpacity_PersistsInvariantCulture()
    {
        // Same invariant-culture pin every other double setter on this
        // service has - a de-CH / fr-FR helm flipping the slider must
        // store "0.7", not "0,7".
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetWeatherOverlayOpacityAsync(0.7);
        await Assert.That(await kv.GetAsync("weatherOverlayOpacity.v1")).IsEqualTo("0.7");
    }

    [Test]
    public async Task WeatherOverlayOpacity_GarbageStored_FallsBackToDefault()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync("weatherOverlayOpacity.v1", "banana");
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.WeatherOverlayOpacity).IsEqualTo(0.5);
    }

    [Test]
    public async Task InvariantCultureOnDoubles()
    {
        // Ensures persisted doubles use '.' regardless of OS locale.
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetCpaAlarmNmAsync(0.75);

        var stored = await kv.GetAsync("cpaAlarmNm.v1");
        await Assert.That(stored).IsEqualTo("0.75");
    }

    [Test]
    public async Task LoadDouble_AcceptsInvariantDot_RegardlessOfStoredFormat()
    {
        // Pin the LOAD direction (the SetCpaAlarmNmAsync test above
        // already pins the SAVE direction). A user on de-CH / fr-FR
        // running an older buggy build might have a "0,5" in
        // localStorage; the loader uses InvariantCulture and
        // must fall back to the default rather than parse a comma as
        // a thousands separator and produce a nonsense threshold.
        // The legacy keys (cpaAlarmThreshold, guardZoneLookaheadMinutes)
        // are read where the current ones are missing
        // (LoadCpaAsync), so an upgrade keeps the helm's values.
        var kv = new InMemoryKv();
        await kv.SetAsync("cpaAlarmThreshold", "0.42");          // canonical (legacy key)
        await kv.SetAsync("guardZoneLookaheadMinutes", "12,5");  // comma locale (legacy key)
        await kv.SetAsync(SettingKeys.WindShiftAlarmThreshold, "garbage"); // corrupt

        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        // Legacy cpaAlarmThreshold migrates into CpaAlarmNm.
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(0.42);
        // Comma-formatted legacy value rejected -> default applied
        // (30 min for the new TcpaAlarmMin tier).
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(30.0);
        // Garbage rejected -> default applied
        await Assert.That(svc.WindShiftAlarmThreshold).IsEqualTo(30.0);
    }

    [Test]
    public async Task OnSettingsChanged_Fires()
    {
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetEnabledChartsAsync(["OSM", "OpenSeaMap", "chart_x"]);

        var svc2 = new AppSettingsService(kv);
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

    [Test]
    public async Task The_Quick_Bar_First_Made_Leaves_Out_A_Vector_Base_Map_Not_Drawn()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "osm\nosm-vector");

        await Assert.That((await LoadAsync(kv)).QuickBarChartIds).IsEquivalentTo(["osm"]);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        return svc;
    }

    [Test]
    public async Task EnabledCharts_Empty_LoadsEmpty()
    {
        // Empty stored value should not produce a single empty-string element.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "");

        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.EnabledChartIds.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Theme_DefaultsToSystem()
    {
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.Theme).IsEqualTo("system");
    }

    [Test]
    public async Task Theme_RoundTrips()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetThemeAsync("light");

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.Theme).IsEqualTo("light");
    }

    [Test]
    public async Task Theme_GarbageFallsBackToSystem()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.Theme, "banana");
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.Theme).IsEqualTo("system");
    }

    [Test]
    public async Task WindShiftLookback_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetWindShiftLookbackMinutesAsync(2);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.WindShiftLookbackMinutes).IsEqualTo(2);
    }

    [Test]
    public async Task TcpaAlarmMin_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetTcpaAlarmMinAsync(15);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.TcpaAlarmMin).IsEqualTo(15);
    }

    [Test]
    public async Task AnchorChainLength_RoundTrip_AndClampsNegativeToZero()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        // Default is 0 ("not entered").
        await Assert.That(svc.AnchorChainLengthMeters).IsEqualTo(0.0);

        await svc.SetAnchorChainLengthMetersAsync(45);
        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);

        var tasks = Enumerable.Range(0, 20).Select(_ => svc.InitializeAsync()).ToArray();
        await Task.WhenAll(tasks);

        // Each key should have been read exactly once, not 20 times.
        await Assert.That(kv.Reads.Count(k => k == SettingKeys.NightMode)).IsEqualTo(1);
    }

    // === Marine POI categories ===
    // Each category is a bool persisted at "marinePoi.{cat}.v1". Defaults
    // to false so a fresh helm doesn't trigger Overpass round-trips on
    // first chart load. Pinned: load -> default false; set -> persist
    // canonical "true"/"false" string; load post-set -> read back the
    // helm's choice.

    [Test]
    public async Task MarinePoi_Defaults_AllFalse()
    {
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.MarinePoiFuelEnabled).IsFalse();
        await Assert.That(svc.MarinePoiMarinaEnabled).IsFalse();
        await Assert.That(svc.MarinePoiHarbourEnabled).IsFalse();
        await Assert.That(svc.MarinePoiMooringEnabled).IsFalse();
        await Assert.That(svc.MarinePoiSlipwayEnabled).IsFalse();
        await Assert.That(svc.MarinePoiPierEnabled).IsFalse();
        await Assert.That(svc.MarinePoiChandleryEnabled).IsFalse();
        await Assert.That(svc.MarinePoiDrinkingWaterEnabled).IsFalse();
        await Assert.That(svc.MarinePoiPumpOutEnabled).IsFalse();
    }

    [Test]
    public async Task MarinePoi_Set_PersistsCanonicalString()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetMarinePoiFuelEnabledAsync(true);
        await svc.SetMarinePoiMarinaEnabledAsync(true);

        await Assert.That(await kv.GetAsync("marinePoi.fuel.v1")).IsEqualTo("true");
        await Assert.That(await kv.GetAsync("marinePoi.marina.v1")).IsEqualTo("true");
    }

    [Test]
    public async Task MarinePoi_RoundTrip_RestoresEnabledSet()
    {
        // Helm enables Fuel + Pump-out; reload the service -> the
        // settings come back as set. Mirrors the "load persisted
        // values" pattern at the top of this file.
        var kv = new InMemoryKv();
        await kv.SetAsync("marinePoi.fuel.v1", "true");
        await kv.SetAsync("marinePoi.pumpOut.v1", "true");

        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.MarinePoiFuelEnabled).IsTrue();
        await Assert.That(svc.MarinePoiPumpOutEnabled).IsTrue();
        // Untouched categories stay at default-false.
        await Assert.That(svc.MarinePoiMarinaEnabled).IsFalse();
    }

    [Test]
    public async Task MarinePoi_Set_FiresOnSettingsChanged()
    {
        // Controller listens via OnSettingsChanged; if the setter
        // skipped the broadcast, a category checkbox flip wouldn't
        // re-render or refetch.
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;
        await svc.SetMarinePoiFuelEnabledAsync(true);
        await Assert.That(fires).IsEqualTo(1);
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
        var svc = new AppSettingsService(kv);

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
        var svc = new AppSettingsService(kv);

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
        var svc = new AppSettingsService(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.WindShiftMinTrueWindSpeed).IsEqualTo(0.0);
        await Assert.That(svc.AnchorAutoRadiusSafetyMargin).IsEqualTo(0.0);
        await Assert.That(svc.AnchorChainLengthMeters).IsEqualTo(0.0);
    }

    [Test]
    public async Task WeatherOverlayOpacity_StoredOutOfRange_LoadClampedToTheSliderRange()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.WeatherOverlayOpacity, "12.5");
        var high = new AppSettingsService(kv);
        await high.InitializeAsync();

        await kv.SetAsync(SettingKeys.WeatherOverlayOpacity, "-1");
        var low = new AppSettingsService(kv);
        await low.InitializeAsync();

        await Assert.That(high.WeatherOverlayOpacity).IsEqualTo(OnaPlotter.Utilities.WeatherOpacity.MaxFraction);
        await Assert.That(low.WeatherOverlayOpacity).IsEqualTo(OnaPlotter.Utilities.WeatherOpacity.MinFraction);
    }

    [Test]
    public async Task DistanceAndRangeRings_StoredNonFinite_LoadAsUsableValues()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.DistanceRingsBaseNm, "NaN");
        await kv.SetAsync(SettingKeys.DistanceRingsCount, "NaN");
        await kv.SetAsync(SettingKeys.RadarRangeRingsCount, "NaN");
        var svc = new AppSettingsService(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(1);
        await Assert.That(svc.RadarRangeRingsCount).IsEqualTo(1);
    }

    // --- Sailing mode ----------------------------------------------

    [Test]
    public async Task SailingMode_DefaultsToCruise()
    {
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.SailingMode).IsEqualTo("cruise");
    }

    [Test]
    [Arguments("cruise")]
    [Arguments("race")]
    public async Task SailingMode_RoundTripsKnownValues(string mode)
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetSailingModeAsync(mode);
        await Assert.That(await kv.GetAsync(SettingKeys.SailingMode)).IsEqualTo(mode);

        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetChartOrderAsync(["base", "seamap", "harbour"]);

        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.KeepScreenAwake).IsTrue();
        await Assert.That(svc.ServerSideApproachAlarms).IsTrue();
    }

    [Test]
    public async Task KeepScreenAwake_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetKeepScreenAwakeAsync(false);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.KeepScreenAwake).IsFalse();
    }

    // --- Keys of older versions ----------------------------------------

    [Test]
    public async Task The_Chart_Engine_An_Older_Version_Stored_Is_Ignored_And_The_Rest_Loads()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync("mapEngine.v1", "leaflet");
        await kv.SetAsync("mapEngine.bootAttempts.v1", "garbage");
        await kv.SetAsync(SettingKeys.KeepScreenAwake, "false");
        await kv.SetAsync(SettingKeys.MapOrientation, "course");
        var svc = new AppSettingsService(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.KeepScreenAwake).IsFalse();
        await Assert.That(svc.MapOrientation).IsEqualTo("course");
        await Assert.That(await kv.GetAsync("mapEngine.v1")).IsEqualTo("leaflet");
    }

    // --- MapView persistence ------------------------------------------

    [Test]
    public async Task MapView_DefaultsToNull_WhenStorageEmpty()
    {
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.MapViewLat).IsNull();
        await Assert.That(svc.MapViewLon).IsNull();
        await Assert.That(svc.MapViewZoom).IsNull();
    }

    [Test]
    public async Task MapView_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetMapViewAsync(47.5231, -122.6402, 14);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.MapViewLat).IsEqualTo(47.5231);
        await Assert.That(svc2.MapViewLon).IsEqualTo(-122.6402);
        await Assert.That(svc2.MapViewZoom).IsEqualTo(14);
    }

    [Test]
    public async Task MapView_SomeTurnsRoundTheWorld_OpensThereAgain()
    {
        var kv = new InMemoryKv();
        await new AppSettingsService(kv).SetMapViewAsync(10, 179 + 720, 8);

        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.MapViewLat).IsNull();
    }

    [Test]
    public async Task MapView_InvariantCulture()
    {
        // Persisted doubles must use '.' separators so a round-trip
        // works on any OS locale.
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: true);

        await Assert.That(svc.BigType).IsTrue();
        await Assert.That(await kv.GetAsync("bigType.v1")).IsEqualTo("true");
    }

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_OnOtherScreens_IsNoOp()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: true);

        await Assert.That(svc.BigType).IsFalse();
    }

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_AfterToggleInSession_IsNoOp()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetSidebarCollapsedAsync(false);
        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsFalse();
    }

    // --- QuickBarChartIds: seeded on first load, persisted thereafter ---

    [Test]
    public async Task QuickBarChartIds_AbsentKey_SeededFromEnabledCharts()
    {
        // First-load-after-upgrade migration: the quickBarChartIds.v1
        // key didn't exist in older builds. The loader must seed it
        // from EnabledChartIds so existing users keep their chart
        // shortcuts in the quick bar; without the seed every helm
        // would land on an empty quick bar after the upgrade.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "OSM\nOpenSeaMap");
        // Note: no quickBarChartIds.v1 key.

        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.QuickBarChartIds.Count).IsEqualTo(2);
        await Assert.That(svc.QuickBarChartIds.Contains("OSM")).IsTrue();
        await Assert.That(svc.QuickBarChartIds.Contains("OpenSeaMap")).IsTrue();
        // The seed should also be persisted so a subsequent load
        // doesn't re-seed (which would silently un-do user removals).
        await Assert.That(await kv.GetAsync("quickBarChartIds.v1")).IsNotNull();
    }

    [Test]
    public async Task QuickBarChartIds_PresentKey_LoadsAsIs_EvenIfDifferentFromEnabled()
    {
        // After the migration has run, the quick bar is independent.
        // A user who removed a chart from the quick bar but kept it
        // enabled overall must see that choice respected on next load.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "OSM\nOpenSeaMap\nCustomChart");
        await kv.SetAsync("quickBarChartIds.v1", "OSM");

        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.QuickBarChartIds.Count).IsEqualTo(1);
        await Assert.That(svc.QuickBarChartIds.Contains("OSM")).IsTrue();
    }

    [Test]
    public async Task QuickBarChartIds_PresentEmptyKey_StaysEmpty()
    {
        // Boundary: a user who explicitly cleared the quick bar
        // persists an empty value. The loader must not "helpfully"
        // re-seed from EnabledChartIds and undo the clear.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "OSM\nOpenSeaMap");
        await kv.SetAsync("quickBarChartIds.v1", "");

        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetQuickBarChartsAsync(["A", "B", "C"]);

        await Assert.That(svc.QuickBarChartIds.Count).IsEqualTo(3);
        await Assert.That(fires).IsEqualTo(1);

        // Reload: persisted set comes back unchanged.
        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetWindHeroModeAsync("true");

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.WindHeroMode).IsEqualTo("true");
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SetWindHeroMode_RejectsUnknownAndFallsBackToApparent()
    {
        // The normaliser allows only "apparent" | "true". A garbage
        // input must collapse to the safe default rather than poison
        // localStorage with a value the renderer can't draw against.
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetWindHeroModeAsync("relative");
        await Assert.That(svc.WindHeroMode).IsEqualTo("apparent");
    }

    [Test]
    public async Task SetMapOrientation_RoundTrips_AndFires()
    {
        // MapOrientation steers the rotation of the chart canvas; the
        // event fire matters because the renderer subscribes and
        // re-projects on every change.
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetFollowBoatAsync(false);
        await svc.SetLaylinesVisibleAsync(true);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.FollowBoat).IsFalse();
        await Assert.That(svc2.LaylinesVisible).IsTrue();
    }

    [Test]
    public async Task SetAtonsVisible_RoundTrips_AndFires()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetAtonsVisibleAsync(false);

        await Assert.That(svc.AtonsVisible).IsFalse();
        await Assert.That(fires).IsEqualTo(1);

        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetHarborModeAsync(true);
        await Assert.That(svc.HarborMode).IsTrue();
        await Assert.That(await kv.GetAsync("harborMode")).IsNull();
        await Assert.That(await kv.GetAsync("harborMode.v1")).IsNull();

        // Fresh load -> back to default false.
        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetDeadmanTimeoutMinutesAsync(0);
        await svc.SetDeadmanNightMinutesAsync(20);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.DeadmanTimeoutMinutes).IsEqualTo(0);
        await Assert.That(svc2.DeadmanNightMinutes).IsEqualTo(20);
    }

    [Test]
    public async Task AnchorIncompleteAlarmMinutes_DefaultsTo5_RoundTrips_AndClamps()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.AnchorIncompleteAlarmMinutes).IsEqualTo(5);

        await svc.SetAnchorIncompleteAlarmMinutesAsync(8);
        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetServerSideApproachAlarmsAsync(false);
        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.ServerSideApproachAlarms).IsFalse();

        await svc2.SetServerSideApproachAlarmsAsync(true);
        var svc3 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.UseServerCollisionAlerts).IsTrue();

        await svc.SetUseServerCollisionAlertsAsync(false);
        await Assert.That(await kv.GetAsync("useServerCollisionAlerts.v1")).IsEqualTo("false");
        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.UseServerCollisionAlerts).IsFalse();

        await svc2.SetUseServerCollisionAlertsAsync(true);
        var svc3 = new AppSettingsService(kv);
        await svc3.InitializeAsync();
        await Assert.That(svc3.UseServerCollisionAlerts).IsTrue();
    }

    [Test]
    public async Task PreferMagneticHeadingAndCourse_RoundTrip()
    {
        // Compass / GPS preferences feed back into NavigationData.
        // Two independent toggles to round-trip, both starting false.
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetPreferMagneticHeadingAsync(true);
        await svc.SetCogReadoutSourceAsync("magneticSmoothed");

        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();
        await Assert.That(svc.AutoAdvanceWaypoints).IsTrue();

        var kv = new InMemoryKv();
        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await svc2.SetAutoAdvanceWaypointsAsync(false);

        var svc3 = new AppSettingsService(kv);
        await svc3.InitializeAsync();
        await Assert.That(svc3.AutoAdvanceWaypoints).IsFalse();
    }

    [Test]
    public async Task BigType_ExpandAllHud_ShowKeyboardHints_RoundTrip()
    {
        // Cluster of accessibility / power-user toggles. Each is its
        // own setter; bundle them so a later wire-up regression
        // (e.g. a copy-paste setter using the wrong key string)
        // surfaces as a single test failure.
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetBigTypeAsync(true);
        await svc.SetExpandAllHudAsync(true);
        await svc.SetShowKeyboardHintsAsync(true);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.BigType).IsTrue();
        await Assert.That(svc2.ExpandAllHud).IsTrue();
        await Assert.That(svc2.ShowKeyboardHints).IsTrue();
    }

    [Test]
    public async Task ShowAutopilotHud_ShowRadarHud_RoundTrip()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetShowAutopilotHudAsync(true);
        await svc.SetShowRadarHudAsync(true);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.ShowAutopilotHud).IsTrue();
        await Assert.That(svc2.ShowRadarHud).IsTrue();
    }

    [Test]
    public async Task SetWindShiftAlarmThreshold_RoundTrips()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetWindShiftAlarmThresholdAsync(20);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.WindShiftAlarmThreshold).IsEqualTo(20);
    }

    [Test]
    public async Task SetAnchorTideSafetyMargin_RoundTrips()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetAnchorTideSafetyMarginAsync(0.75);

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.AnchorTideSafetyMargin).IsEqualTo(0.75);
    }

    // --- Storage error handling (LoadString swallow + Save swallow) ---

    [Test]
    public async Task Initialize_StorageThrows_FallsBackToDefaults()
    {
        // The store throws JSException when localStorage is disabled
        // (private browsing). Reads must swallow that and use defaults
        // so the app doesn't crash on first paint - "missing key"
        // and "storage disabled" are the same outcome from the
        // service's perspective.
        var kv = new ThrowingKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();   // must not throw
        await Assert.That(svc.NightMode).IsFalse();
        await Assert.That(svc.DepthAlarmThreshold).IsEqualTo(2.0);
    }

    [Test]
    public async Task Save_StorageThrows_DoesNotCrash()
    {
        // Symmetric: writes must swallow JSException too (see Save()
        // catch block). The user sees nothing persisted, but the app
        // keeps running. Pin so the catch isn't accidentally narrowed.
        var kv = new ThrowingKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        // Should not throw - the in-memory state still updates even
        // though the persisted value is lost.
        await svc.SetNightModeAsync(true);
        await Assert.That(svc.NightMode).IsTrue();
    }

    [Test]
    public async Task MarkManualNightToggleAsync_PersistsTheSunCluster()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.MarkManualNightToggleAsync(sunCluster: "day");
        await Assert.That(svc.LastManualNightOverrideSunCluster).IsEqualTo("day");

        var svc2 = new AppSettingsService(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.LastManualNightOverrideSunCluster).IsEqualTo("day");

        // Cluster transition simulated: clearing the override must
        // null the persisted cluster so a fresh load doesn't reapply
        // a stale suppression.
        await svc2.ClearManualNightOverrideAsync();
        var svc3 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetChartUpscaleEnabledAsync(true);
        await svc.SetChartUpscaleLevelsAsync(3);

        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await svc.SetChartUpscaleEnabledAsync(enabled);
        await svc.SetChartUpscaleLevelsAsync(levels);

        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new ThrowingKv());
        await svc.InitializeAsync();

        await svc.SetChartUpscaleEnabledAsync(false);

        await Assert.That(svc.ChartUpscaleEnabled).IsFalse();
    }

    [Test]
    public async Task SetChartUpscaleLevelsAsync_StorageThrows_KeepsInMemoryStateAndDoesNotCrash()
    {
        var svc = new AppSettingsService(new ThrowingKv());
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
        var svc = new AppSettingsService(kv);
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
    // (LoadDouble accepts these; the clamp catches the overflow)
    [Arguments("Infinity", 5)]      // (int)+Inf saturates to int.MaxValue, clamp -> 5
    [Arguments("-Infinity", 0)]     // (int)-Inf saturates to int.MinValue, clamp -> 0
    [Arguments("1e308", 5)]         // double-overflow region
    [Arguments("-1e308", 0)]
    [Arguments("9999999999999", 5)] // long > int.MaxValue, cast then clamp
    [Arguments("-9999999999999", 0)]
    [Arguments("NaN", 0)]           // parses, and (int)NaN is 0
    // Not a number at all: the default, not 0, which would switch the
    // overzoom off for a helm who has it on.
    [Arguments("banana", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("2,5", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    public async Task ChartUpscaleLevels_StoredValue_LoadsClamped(
        string stored, int expected)
    {
        // Feeds literal localStorage values through the InitializeAsync
        // load path. Covers the "(int)await LoadDouble" cast plus the
        // ClampLevels guard. The arguments are split into two visual
        // groups by the comments above: the first group is "pinned by
        // cast semantics" (a refactor that switched to Math.Floor or
        // dropped IsFinite would surface); the second is "pinned by
        // clamp" (LoadDouble currently accepts these but ClampLevels
        // catches the result - a regression that drops Math.Clamp
        // would surface).
        var kv = new InMemoryKv();
        await kv.SetAsync("chartUpscaleLevels.v1", stored);
        var svc = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartUpscaleEnabled).IsFalse();
    }

    [Test]
    public async Task MarkChartsSeededAsync_PersistsAndReflects()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartsSeeded).IsFalse();

        await svc.MarkChartsSeededAsync();
        await Assert.That(svc.ChartsSeeded).IsTrue();

        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
        await svc.InitializeAsync();

        await Assert.That(svc.DistanceRingsEnabled).IsFalse();
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(4);
    }

    [Test]
    public async Task DistanceRings_RoundTripsPersistedValues()
    {
        var kv = new InMemoryKv();
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        await svc.SetDistanceRingsEnabledAsync(true);
        await svc.SetDistanceRingsBaseNmAsync(0.25);
        await svc.SetDistanceRingsCountAsync(6);

        var svc2 = new AppSettingsService(kv);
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
        var svc = new AppSettingsService(new InMemoryKv());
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
        var svc = new AppSettingsService(new InMemoryKv());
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

        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.DistanceRingsEnabled).IsTrue();
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(4);
    }

    private sealed class ThrowingKv : IKeyValueStore
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => throw new Microsoft.JSInterop.JSException("storage disabled (test)");
        public Task SetAsync(string key, string value, CancellationToken ct = default)
            => throw new Microsoft.JSInterop.JSException("storage disabled (test)");
        public Task RemoveAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }
}
