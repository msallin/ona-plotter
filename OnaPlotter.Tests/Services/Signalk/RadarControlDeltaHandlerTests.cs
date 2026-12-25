using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests.Services.Signalk;

/// <summary>
/// The radar control values the mayara plugin relays onto the Signal K
/// stream: path parsing (radar ids may contain dots), the value shapes
/// accepted for the controls read, and what lands in the store.
/// </summary>
public class RadarControlDeltaHandlerTests
{
    private static (RadarControlDeltaHandler handler, RadarStateStore store) NewHandler()
    {
        var store = new RadarStateStore(new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow)), new FakeBaseUrl());
        return (new RadarControlDeltaHandler(store), store);
    }

    private static DeltaValue Element(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // --- path parsing ---------------------------------------------------

    [Test]
    [Arguments("radars.nav0231A.controls.power", "nav0231A", "power")]
    [Arguments("radars.192.168.1.42.controls.range", "192.168.1.42", "range")]
    [Arguments("radars.r.controls.gain", "r", "gain")]
    public async Task TryParsePath_SplitsIdAndControl(string path, string id, string control)
    {
        bool ok = RadarControlDeltaHandler.TryParsePath(path, out var radarId, out var controlId);
        string parsedId = radarId.ToString();
        string parsedControl = controlId.ToString();

        await Assert.That(ok).IsTrue();
        await Assert.That(parsedId).IsEqualTo(id);
        await Assert.That(parsedControl).IsEqualTo(control);
    }

    [Test]
    [Arguments("radars.nav0231A.targets.7")]
    [Arguments("radars.nav0231A.targets.7.position")]
    [Arguments("radars..controls.power")]
    [Arguments("radars.nav0231A.controls.")]
    [Arguments("radars.controls.power")]
    [Arguments("navigation.headingTrue")]
    [Arguments("")]
    public async Task TryParsePath_RejectsNonControlPaths(string path)
    {
        bool ok = RadarControlDeltaHandler.TryParsePath(path, out _, out _);
        await Assert.That(ok).IsFalse();
    }

    // --- power ------------------------------------------------------------

    [Test]
    [Arguments(0, "off")]
    [Arguments(1, "standby")]
    [Arguments(2, "transmit")]
    [Arguments(3, "warming")]
    [Arguments(4, "off")]
    public async Task Power_Number_MapsToStatus(int power, string status)
    {
        var (h, store) = NewHandler();

        await Assert.That(h.Apply("radars.nav0231A.controls.power", (double)power)).IsTrue();
        await Assert.That(store.Entries["nav0231A"].Status).IsEqualTo(status);
    }

    [Test]
    public async Task Power_NumericStringOrValueObject_IsRead()
    {
        var (h, store) = NewHandler();

        await Assert.That(h.Apply("radars.a.controls.power", "2")).IsTrue();
        await Assert.That(h.Apply("radars.b.controls.power", Element("""{"value":1}"""))).IsTrue();
        await Assert.That(h.Apply("radars.c.controls.power", Element("""{"value":"3"}"""))).IsTrue();

        await Assert.That(store.Entries["a"].Status).IsEqualTo("transmit");
        await Assert.That(store.Entries["b"].Status).IsEqualTo("standby");
        await Assert.That(store.Entries["c"].Status).IsEqualTo("warming");
    }

    [Test]
    public async Task Power_OutsideEnum_IsConsumed_ButSetsNoStatus()
    {
        // A power value outside 0..4 is still a radar value on the
        // stream (the stream covers the radar) but no confident status.
        var (h, store) = NewHandler();

        await Assert.That(h.Apply("radars.a.controls.power", 7.0)).IsTrue();
        await Assert.That(store.Entries.ContainsKey("a")).IsFalse();
        await Assert.That(store.Covers("a")).IsTrue();
    }

    [Test]
    public async Task Power_Unreadable_IsNotConsumed()
    {
        var (h, store) = NewHandler();

        await Assert.That(h.Apply("radars.a.controls.power", 2.5)).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.power", "on")).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.power", DeltaValue.Null)).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.power", true)).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.power", Element("""{"auto":true}"""))).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.power", Element("[2]"))).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.power", 1e12)).IsFalse();
        await Assert.That(store.Covers("a")).IsFalse();
    }

    // --- range ------------------------------------------------------------

    [Test]
    public async Task Range_NumberStringOrValueObject_StoresMetres()
    {
        var (h, store) = NewHandler();

        await Assert.That(h.Apply("radars.a.controls.range", 1852.0)).IsTrue();
        await Assert.That(h.Apply("radars.b.controls.range", "5556")).IsTrue();
        await Assert.That(h.Apply("radars.c.controls.range", Element("""{"value":926.4}"""))).IsTrue();
        await Assert.That(h.Apply("radars.d.controls.range", Element("""{"value":"22224"}"""))).IsTrue();

        await Assert.That(store.Entries["a"].Range).IsEqualTo(1852);
        await Assert.That(store.Entries["b"].Range).IsEqualTo(5556);
        await Assert.That(store.Entries["c"].Range).IsEqualTo(926);
        await Assert.That(store.Entries["d"].Range).IsEqualTo(22224);
    }

    [Test]
    public async Task Range_NotAPositiveMetreCount_IsNotConsumed()
    {
        var (h, store) = NewHandler();

        await Assert.That(h.Apply("radars.a.controls.range", 0.0)).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.range", -5.0)).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.range", "far")).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.range", DeltaValue.Null)).IsFalse();
        await Assert.That(store.Entries).IsEmpty();
    }

    [Test]
    public async Task PowerThenRange_ShareOneEntry()
    {
        var (h, store) = NewHandler();

        h.Apply("radars.192.168.1.42.controls.power", 2.0);
        h.Apply("radars.192.168.1.42.controls.range", 1852.0);

        await Assert.That(store.Entries["192.168.1.42"]).IsEqualTo(
            new RadarLiveEntry("transmit", TestClock.FixedUtcNow, 1852, TestClock.FixedUtcNow));
    }

    [Test]
    public async Task ObservedTime_StampsTheValue()
    {
        // The update's timestamp, not the arrival time: a value the
        // server replays on resubscribe keeps its age.
        var (h, store) = NewHandler();
        var observed = TestClock.FixedUtcNow.AddMinutes(-20);

        h.Apply("radars.a.controls.power", 2.0, observed);
        h.Apply("radars.a.controls.range", 1852.0, observed);

        await Assert.That(store.Entries["a"]).IsEqualTo(new RadarLiveEntry("transmit", observed, 1852, observed));
    }

    // --- antenna offset ---------------------------------------------------

    [Test]
    public async Task AntennaOffset_StoresEachHalfWithItsOwnTime()
    {
        var (h, store) = NewHandler();
        var observed = TestClock.FixedUtcNow.AddMinutes(-20);

        await Assert.That(h.Apply("radars.a.controls.antennaForward", -3.2, observed)).IsTrue();
        await Assert.That(h.Apply("radars.a.controls.antennaStarboard", Element("""{"value":1.5}"""))).IsTrue();
        // An older value changes nothing.
        h.Apply("radars.a.controls.antennaStarboard", 9.0, observed);

        await Assert.That(store.Entries["a"]).IsEqualTo(RadarLiveEntry.Unknown with
        {
            AntennaForward = -3.2,
            AntennaForwardUtc = observed,
            AntennaStarboard = 1.5,
            AntennaStarboardUtc = TestClock.FixedUtcNow,
        });
    }

    [Test]
    public async Task AntennaOffset_NoBelievableMetres_IsNotConsumed()
    {
        var (h, store) = NewHandler();

        await Assert.That(h.Apply("radars.a.controls.antennaForward", 100.5)).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.antennaStarboard", "aft")).IsFalse();
        await Assert.That(h.Apply("radars.a.controls.antennaStarboard", DeltaValue.Null)).IsFalse();
        await Assert.That(store.Entries).IsEmpty();
    }

    // --- not ours ------------------------------------------------------------

    [Test]
    [Arguments("radars.a.controls.gain")]
    [Arguments("radars.a.controls.power.value")]
    [Arguments("radars.a.targets.7")]
    public async Task OtherPaths_AreNotConsumed(string path)
    {
        var (h, store) = NewHandler();

        await Assert.That(h.Apply(path, 2.0)).IsFalse();
        await Assert.That(store.Covers("a")).IsFalse();
    }
}
