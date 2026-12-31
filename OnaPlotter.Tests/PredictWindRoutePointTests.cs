using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the decoding of PredictWind Offshore route point names
/// ("20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009") into the short
/// description shown per waypoint, and that anything else is left alone.
/// </summary>
public class PredictWindRoutePointTests
{
    [Test]
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009",
        "2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa")]
    [Arguments("20261215-1600-TWS13.9-TWD208-TWA65S-Pres1009",
        "2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa")]
    [Arguments("20261215-1800-TWS7-TWD5-TWA174P-Pres998",
        "2026-12-15 18:00 · TWS 7 kn · TWD 5° · TWA 174° P · 998 hPa")]
    [Arguments("  20270101-0000-TWS0-TWD360-TWA0S-Pres1040 ",
        "2027-01-01 00:00 · TWS 0 kn · TWD 360° · TWA 0° S · 1040 hPa")]
    [Arguments("20261215-2359-TWS45,25-TWD000-TWA180P-Pres0950",
        "2026-12-15 23:59 · TWS 45.25 kn · TWD 0° · TWA 180° P · 950 hPa")]
    public async Task TryDescribe_PredictWindName_IsDecoded(string name, string expected)
    {
        var ok = PredictWindRoutePoint.TryDescribe(name, out var description);
        await Assert.That(ok).IsTrue();
        await Assert.That(description).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("Buoy A")]
    [Arguments("WP3")]
    [Arguments("20261345-1600-TWS13,9-TWD208-TWA65S-Pres1009")] // month 13
    [Arguments("20261215-2460-TWS13,9-TWD208-TWA65S-Pres1009")] // hour 24
    [Arguments("2026121-1600-TWS13,9-TWD208-TWA65S-Pres1009")]  // 7-digit date
    [Arguments("20261215-1600-TWS13,9-TWD361-TWA65S-Pres1009")] // TWD > 360
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA181S-Pres1009")] // TWA > 180
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA65X-Pres1009")] // side not S / P
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA65-Pres1009")]  // side missing
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA65S")]          // pressure missing
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009-X")] // extra part
    [Arguments("20261215-1600-TWS-TWD208-TWA65S-Pres1009")]     // empty TWS
    [Arguments("20261215-1600-TWS13,-TWD208-TWA65S-Pres1009")]  // dangling separator
    [Arguments("20261215-1600-TWS1,2,3-TWD208-TWA65S-Pres1009")] // two separators
    [Arguments("20261215-1600-tws13,9-TWD208-TWA65S-Pres1009")] // lower-case tag
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA65S-Pres10090")] // 5-digit pressure
    [Arguments("20261215-160-TWS13,9-TWD208-TWA65S-Pres1009")]   // 3-digit time
    [Arguments("20261215-1600-TWSx-TWD208-TWA65S-Pres1009")]     // no digits
    [Arguments("20261215-1600-TWS13,9-XYZ208-TWA65S-Pres1009")]  // other tag for TWD
    [Arguments("20261215-1600-TWS13,9-TWD2x8-TWA65S-Pres1009")]  // no digits
    [Arguments("2026121-51600-TWS13,9-TWD208-TWA65S-Pres1009")]  // date and time run into each other
    [Arguments("20261215-1600-TWS13,9-TWD208-TWAS-Pres1009")]    // side only
    [Arguments("20261215-1600-TWS13,9-TWD208-XYZ65S-Pres1009")]  // other tag for TWA
    [Arguments("20261215-1600-TWS13,9-TWD208-TWAxS-Pres1009")]   // no digits
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA65S-hPa1009")]   // other tag for pressure
    [Arguments("20261215-1600-TWS13,9-TWD208-TWA65S-Pres99")]    // 2-digit pressure
    [Arguments("20261215-1600-TWS13,999-TWD208-TWA65S-Pres1009")] // 3 decimals
    [Arguments("20261215-1600-TWS1234-TWD208-TWA65S-Pres1009")]  // 4-digit speed
    [Arguments("20261215-1600-TWSx,5-TWD208-TWA65S-Pres1009")]   // no digits before the separator
    public async Task TryDescribe_OtherNames_AreRejected(string? name)
    {
        var ok = PredictWindRoutePoint.TryDescribe(name, out var description);
        await Assert.That(ok).IsFalse();
        await Assert.That(description).IsEqualTo("");
    }
}
