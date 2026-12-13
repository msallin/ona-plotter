using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the weather display formatting: SI in, the helm's units out.
/// </summary>
public class WeatherFormatTests
{
    private static readonly TimeZoneInfo UtcPlus1 =
        TimeZoneInfo.CreateCustomTimeZone("UTC+1", TimeSpan.FromHours(1), "UTC+1", "UTC+1");
    private static readonly DateTime Now = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Clock_SameLocalDay_IsHoursAndMinutes()
    {
        await Assert.That(WeatherFormat.Clock(Now.AddHours(7), Now, UtcPlus1)).IsEqualTo("18:00");
    }

    [Test]
    public async Task Clock_OtherLocalDay_CarriesTheDate()
    {
        await Assert.That(WeatherFormat.Clock(Now.AddHours(20), Now, UtcPlus1)).IsEqualTo("14.12 07:00");
        // 23:30Z is already the next day at UTC+1.
        await Assert.That(WeatherFormat.Clock(new DateTime(2026, 12, 13, 23, 30, 0, DateTimeKind.Utc), Now, UtcPlus1))
            .IsEqualTo("14.12 00:30");
    }
}
