using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the no-persistence contract for <see cref="AppSettingsService.HarborMode"/>.
/// Helm explicitly asked for in-memory only: every fresh page load
/// must start with collision alarms armed so a forgotten Harbour mode
/// can't silently ride into open water. Test mirrors the storage
/// pattern of the other AppSettingsService tests: a fake KV store
/// captures every Set call, and the test asserts no Set landed for
/// the harbor key.
/// </summary>
public class HarborModeSettingsTests
{
    [Test]
    public async Task HarborMode_DefaultsFalse_OnFreshInitialize()
    {
        var kv = new RecordingKv();
        var s = SettingsServiceFactory.Create(kv);
        await s.InitializeAsync();
        await Assert.That(s.HarborMode).IsFalse();
    }

    [Test]
    public async Task SetHarborModeAsync_FlipsFlag_WithoutPersisting()
    {
        var kv = new RecordingKv();
        var s = SettingsServiceFactory.Create(kv);
        await s.InitializeAsync();

        await s.SetHarborModeAsync(true);
        await Assert.That(s.HarborMode).IsTrue();

        // The crux of the no-persistence contract: a forgotten Harbour
        // mode should never come back on the next reload. Confirmed
        // by inspecting the fake KV: no key matching the harbor flag
        // should have been written.
        bool anyHarborKey = kv.Values.Keys.Any(k =>
            k.Contains("harbor", StringComparison.OrdinalIgnoreCase));
        await Assert.That(anyHarborKey).IsFalse();
    }

    [Test]
    public async Task SetHarborModeAsync_FiresOnSettingsChanged()
    {
        // The bar's More-menu Harbour button + the AIS push +
        // CpaAlarmRule + the chart's harbour mode all hang off the
        // OnSettingsChanged event. Without the fire, only the C#
        // flag would change; the rest of the bundle would lag until
        // the next unrelated settings tick.
        var kv = new RecordingKv();
        var s = SettingsServiceFactory.Create(kv);
        await s.InitializeAsync();

        int fired = 0;
        s.OnSettingsChanged += () => fired++;

        await s.SetHarborModeAsync(true);
        await Assert.That(fired).IsEqualTo(1);

        // Toggling to the same value is a no-op (no spurious event).
        await s.SetHarborModeAsync(true);
        await Assert.That(fired).IsEqualTo(1);

        await s.SetHarborModeAsync(false);
        await Assert.That(fired).IsEqualTo(2);
    }

    [Test]
    public async Task HarborMode_DoesNotRehydrate_FromExistingKv()
    {
        // Simulate a previous run where someone (legitimately or via
        // a regression) wrote "true" under any plausible Harbour key.
        // After InitializeAsync the flag must still be false.
        var kv = new RecordingKv();
        kv.Values["harborMode"] = "true";
        kv.Values["harborMode.v1"] = "true";
        kv.Values["harbor"] = "true";

        var s = SettingsServiceFactory.Create(kv);
        await s.InitializeAsync();
        await Assert.That(s.HarborMode).IsFalse();
    }

    [Test]
    public async Task HarborMode_NoLoadAttempt_AtAnyHarborKey()
    {
        // Pin not just "the flag is false" but "no GetAsync was even
        // CALLED for a harbor-prefixed key". A regression that
        // accidentally adds a Setting.Bool("harborMode.v2", false)
        // would silently rehydrate from any future KV key the helm
        // typed - catching that here means CI fails
        // the moment a load path appears, not after a helm complains
        // their forgotten Harbour mode came back on next sail.
        var kv = new RecordingKv();
        var s = SettingsServiceFactory.Create(kv);
        await s.InitializeAsync();

        bool anyHarborKey = kv.Reads.Any(k =>
            k.Contains("harbor", StringComparison.OrdinalIgnoreCase));
        await Assert.That(anyHarborKey).IsFalse();
    }
}
