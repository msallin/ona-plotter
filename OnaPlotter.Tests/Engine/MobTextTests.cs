using OnaPlotter.Engine.Layers;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MobText"/>: the active MOB's pin label (raised, elapsed,
/// position) and line label (bearing and distance), with the elapsed time
/// stepping at most every 10 s.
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
    public async Task The_Elapsed_Time_Reads_In_Seconds_Minutes_Or_Hours(long shown, string text)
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
    [Arguments(7.4, 0.5, "007°T / 0.50 nm")]
    [Arguments(359.6, 1.0, "000°T / 1.00 nm")]
    [Arguments(360.0, 0.0, "000°T / 0.00 nm")]
    [Arguments(double.NaN, double.NaN, "000°T / 0.00 nm")]
    [Arguments(double.PositiveInfinity, double.PositiveInfinity, "000°T / 0.00 nm")]
    public async Task The_Line_Label_Is_The_True_Bearing_And_The_Distance(double bearing, double nm, string text)
    {
        var buffer = new char[MobText.MaxBearingChars];

        bool fits = MobText.TryWriteBearing(buffer, bearing, nm * 1852, Unit.NauticalMiles, out int written);

        await Assert.That(fits).IsTrue();
        await Assert.That(new string(buffer, 0, written)).IsEqualTo(text);
    }

    [Test]
    public async Task A_Buffer_Too_Short_For_The_Line_Label_Says_So()
    {
        const string text = "123°T / 1.00 nm";
        bool Fits(int length) => MobText.TryWriteBearing(new char[length], 123, 1852, Unit.NauticalMiles, out _);
        await Assert.That(Fits(text.Length)).IsTrue();
        await Assert.That(Enumerable.Range(0, text.Length).Any(Fits)).IsFalse();
    }
}
