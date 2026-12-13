using OnaPlotter.Components.Pages;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the Paths page's radar group: the Radar API requirement in its
/// title (with what an unsupported server reports) and the value column
/// of the stream-fed control rows.
/// </summary>
public class PathsRadarTests
{
    [Test]
    public async Task Group_Title_States_The_Requirement()
    {
        await Assert.That(Paths.RadarGroupTitle(false, "3.4.0"))
            .IsEqualTo("Radar API 3.4.0+ REQUIRED (signalk-server with the mayara plugin)");
    }

    [Test]
    [Arguments("3.3.0", "server reports 3.3.0, radar overlay off")]
    [Arguments(null, "server reports no version, radar overlay off")]
    public async Task Group_Title_Names_What_An_Unsupported_Server_Reports(string? version, string tail)
    {
        await Assert.That(Paths.RadarGroupTitle(true, version)).EndsWith(tail);
    }

    [Test]
    public async Task Stream_Value_Lists_Each_Radar_With_A_Value()
    {
        // Dual-range HALO: A transmits, B's status hasn't arrived yet.
        var at = TestClock.FixedUtcNow;
        var entries = new Dictionary<string, RadarLiveEntry>
        {
            ["nav0231B"] = new(null, null, 3704, at),
            ["nav0231A"] = new("transmit", at, 1852, at),
        };

        await Assert.That(Paths.RadarStreamValue(entries, e => e.Status)).IsEqualTo("nav0231A transmit");
        await Assert.That(Paths.RadarStreamValue(entries, e => e.Range?.ToString()))
            .IsEqualTo("nav0231A 1852, nav0231B 3704");
    }

    [Test]
    public async Task Stream_Value_Null_Until_The_Stream_Named_A_Radar()
    {
        await Assert.That(Paths.RadarStreamValue(new Dictionary<string, RadarLiveEntry>(), e => e.Status)).IsNull();
        var entries = new Dictionary<string, RadarLiveEntry> { ["r1"] = new(null, null, 926, TestClock.FixedUtcNow) };
        await Assert.That(Paths.RadarStreamValue(entries, e => e.Status)).IsNull();
    }
}
