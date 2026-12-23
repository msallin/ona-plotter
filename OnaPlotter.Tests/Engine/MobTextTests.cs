using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MobText"/>: the active MOB's pin label (raised, elapsed,
/// position) and line label (bearing and distance), as
/// <c>waypointLayer.js</c> writes them, with the elapsed time stepping at
/// most every 10 s.
/// </summary>
public class MobTextTests
{
    [Test]
    [Arguments(-5.0, 0L)]
    [Arguments(double.NaN, 0L)]
    [Arguments(0.0, 0L)]
    [Arguments(9.99, 0L)]
    [Arguments(10.0, 10L)]
    [Arguments(59.9, 50L)]
    [Arguments(60.0, 60L)]
    [Arguments(125.0, 120L)]
    [Arguments(3_659.0, 3_600L)]
    [Arguments(3_725.0, 3_720L)]
    public async Task The_Elapsed_Time_Steps_By_Ten_Seconds_Then_By_The_Minute(double seconds, long shown)
    {
        await Assert.That(MobText.ShownSeconds(seconds)).IsEqualTo(shown);
    }

    [Test]
    [Arguments(0L, "T+0s")]
    [Arguments(50L, "T+50s")]
    [Arguments(60L, "T+1m")]
    [Arguments(3_540L, "T+59m")]
    [Arguments(3_600L, "T+1h0m")]
    [Arguments(3_900L, "T+1h5m")]
    public async Task The_Elapsed_Time_Reads_As_Format_Js_Mob_Elapsed(long shown, string text)
    {
        await Assert.That(MobText.Elapsed(shown)).IsEqualTo(text);
    }

    [Test]
    public async Task The_Pin_Label_Is_The_Raise_Time_On_The_Helms_Clock_The_Elapsed_Time_And_The_Position()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromHours(2), "helm", "helm");
        string clock = MobText.ClockOf(new DateTimeOffset(2026, 12, 21, 12, 32, 7, TimeSpan.Zero), zone);

        await Assert.That(clock).IsEqualTo("14:32:07");
        await Assert.That(MobText.Pin(clock, 180, "47.50000°N 8.50000°E"))
            .IsEqualTo("MOB 14:32:07 T+3m\n47.50000°N 8.50000°E");
    }

    [Test]
    [Arguments(123.4, 0.4549, "123°T / 0.45 nm")]
    [Arguments(359.6, 1.0, "0°T / 1.00 nm")]
    [Arguments(-0.4, 0.0, "0°T / 0.00 nm")]
    [Arguments(double.NaN, double.NaN, "0°T / 0.00 nm")]
    public async Task The_Line_Label_Is_The_True_Bearing_And_The_Distance(double bearing, double nm, string text)
    {
        var buffer = new char[MobText.MaxBearingChars];

        bool fits = MobText.TryWriteBearing(buffer, bearing, nm, out int written);

        await Assert.That(fits).IsTrue();
        await Assert.That(new string(buffer, 0, written)).IsEqualTo(text);
    }

    [Test]
    public async Task Writing_The_Line_Label_Allocates_Nothing_And_A_Short_Buffer_Says_So()
    {
        var buffer = new char[MobText.MaxBearingChars];
        double nm = 0;
        long allocated = Allocations.MinOf(() =>
        {
            nm += 0.001;
            MobText.TryWriteBearing(buffer, 123, nm, out _);
        }, iterations: 100);

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(MobText.TryWriteBearing(new char[4], 123, 1, out _)).IsFalse();
    }
}
