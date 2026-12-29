using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>When <see cref="AutoNight"/> switches night mode.</summary>
public class AutoNightTests
{
    private readonly FakeTimeProvider _clock = new(TestClock.FixedUtcNow);
    private readonly AppSettingsService _settings = SettingsServiceFactory.Create(new InMemoryKv());

    private async Task<AutoNight> NewAsync(bool auto = true)
    {
        await _settings.InitializeAsync();
        await _settings.SetNightModeAutoAsync(auto);
        return new(_settings, _clock);
    }

    [Test]
    [Arguments("dusk", false, true)]
    [Arguments("night", false, true)]
    [Arguments("dawn", true, false)]
    [Arguments("day", true, false)]
    [Arguments(null, true, true)]
    [Arguments("nauticalDawn", true, true)]
    public async Task Follows_The_Sun_And_Leaves_An_Unknown_One_Alone(string? sun, bool before, bool after)
    {
        var night = await NewAsync();
        await _settings.SetNightModeAsync(before);
        await night.FollowAsync(sun);
        await Assert.That(_settings.NightMode).IsEqualTo(after);
    }

    [Test]
    public async Task Does_Nothing_Unless_The_Helm_Chose_It()
    {
        var night = await NewAsync(auto: false);
        await night.FollowAsync("night");
        await Assert.That(_settings.NightMode).IsFalse();
    }

    [Test]
    public async Task Looks_At_The_Sun_Once_Per_Interval()
    {
        var night = await NewAsync();
        // An unknown sun is no look: the first known one counts at once.
        await night.FollowAsync(null);
        await night.FollowAsync("day");
        _clock.Advance(AutoNight.Interval - TimeSpan.FromMilliseconds(1));
        await night.FollowAsync("dusk");
        await Assert.That(_settings.NightMode).IsFalse();

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await night.FollowAsync("dusk");
        await Assert.That(_settings.NightMode).IsTrue();
    }

    [Test]
    public async Task A_Manual_Toggle_Holds_Until_The_Sun_Changes()
    {
        var night = await NewAsync();
        await night.FollowAsync("dusk");
        await NightToggle.ToggleAsync(_settings, "dusk");

        _clock.Advance(AutoNight.Interval);
        await night.FollowAsync("night");
        await Assert.That(_settings.NightMode).IsFalse();

        // The day it goes on into is the state the helm chose already; the
        // choice is over all the same.
        _clock.Advance(AutoNight.Interval);
        await night.FollowAsync("dawn");
        await Assert.That(_settings.NightMode).IsFalse();
        await Assert.That(_settings.LastManualNightOverrideSunCluster).IsNull();

        _clock.Advance(AutoNight.Interval);
        await night.FollowAsync("dusk");
        await Assert.That(_settings.NightMode).IsTrue();
    }
}
