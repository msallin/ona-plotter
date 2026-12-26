using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the fetch-through-cache path every forecast consumer shares.
/// </summary>
public class PointForecastSourceTests
{
    private static (PointForecastSource Source, FakeWeatherApi Api, FakeTimeProvider Time) Create()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var api = new FakeWeatherApi();
        return (new PointForecastSource(api, new PointForecastCache(time), time), api, time);
    }

    [Test]
    public async Task SecondAskInTheSameCell_IsServedFromTheCache_WithTheOriginalFetchTime()
    {
        var (source, api, time) = Create();
        await source.GetAsync(47.35, 8.55, 36, TimeSpan.FromMinutes(30));
        time.Advance(TimeSpan.FromMinutes(10));

        var r = await source.GetAsync(47.36, 8.56, 24, TimeSpan.FromMinutes(30));

        await Assert.That(api.ForecastCalls.Count).IsEqualTo(1);
        await Assert.That(r.Value!.FetchedUtc).IsEqualTo(TestClock.FixedUtcNow);
        // The answer carries the position that was asked for.
        await Assert.That(r.Value.Latitude).IsEqualTo(47.36);
    }

    [Test]
    public async Task StaleOrShortEntry_IsRefetched()
    {
        var (source, api, time) = Create();
        await source.GetAsync(47.35, 8.55, 36, TimeSpan.FromMinutes(30));

        await source.GetAsync(47.35, 8.55, 72, TimeSpan.FromMinutes(30));
        time.Advance(TimeSpan.FromMinutes(30));
        var r = await source.GetAsync(47.35, 8.55, 36, TimeSpan.FromMinutes(30));

        // A refresh for fewer hours leaves the reader of the later ones his.
        await Assert.That(api.ForecastCalls.Select(c => c.Count)).IsEquivalentTo(new[] { 36, 72, 72 });
        await Assert.That(r.Value!.FetchedUtc).IsEqualTo(TestClock.FixedUtcNow.AddMinutes(30));
    }

    [Test]
    public async Task Failure_PassesStatusAndMessage_AndCachesNothing()
    {
        var (source, api, _) = Create();
        api.Forecast = (_, _, _) => FakeWeatherApi.Fail<IReadOnlyList<WeatherPoint>>(400, "open-meteo");

        var r = await source.GetAsync(47.35, 8.55, 36, TimeSpan.FromMinutes(30));
        await source.GetAsync(47.35, 8.55, 36, TimeSpan.FromMinutes(30));

        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.StatusCode).IsEqualTo(400);
        await Assert.That(r.Error).IsEqualTo("open-meteo");
        await Assert.That(api.ForecastCalls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task TryGetHeld_GivesWhatIsHeld_UpToItsAge_AndAsksNobody()
    {
        var (source, api, time) = Create();
        await Assert.That(source.TryGetHeld(47.35, 8.55, TimeSpan.FromHours(24), out _)).IsFalse();
        await source.GetAsync(47.35, 8.55, 36, TimeSpan.FromMinutes(30));
        time.Advance(TimeSpan.FromHours(23));

        await Assert.That(source.TryGetHeld(47.36, 8.56, TimeSpan.FromHours(24), out var held)).IsTrue();
        await Assert.That((held.FetchedUtc, held.Count)).IsEqualTo((TestClock.FixedUtcNow, 36));
        await Assert.That(source.TryGetHeld(47.36, 8.56, TimeSpan.FromHours(23), out _)).IsFalse();
        await Assert.That(api.ForecastCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AnAnswerOnItsWayWhenTheCacheIsCleared_IsNotHeld()
    {
        var (source, api, _) = Create();
        var pending = api.Pending = new TaskCompletionSource();
        var asked = source.GetAsync(47.35, 8.55, 36, TimeSpan.FromMinutes(30));

        source.ClearCache();
        pending.SetResult();

        await Assert.That((await asked).Success).IsTrue();
        await Assert.That(source.TryGetHeld(47.35, 8.55, TimeSpan.FromHours(24), out _)).IsFalse();
    }
}
