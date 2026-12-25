using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the on/off + preview/commit split for the weather overlay.
/// The slider preview path explicitly does NOT persist; the commit
/// path does. Reversing those would either thrash localStorage or
/// silently drop the helm's final pick.
/// </summary>
public class WeatherOverlayControllerTests
{
    private sealed class FakeWeather : IWeatherLayer
    {
        public List<(string url, double opacity)> WeatherSets { get; } = [];
        public List<double> OpacityUpdates { get; } = [];
        public int WeatherClears { get; private set; }
        public Exception? Failure { get; set; }

        public void SetWeatherOverlay(string tileUrl, double opacity)
        {
            if (Failure is not null) throw Failure;
            WeatherSets.Add((tileUrl, opacity));
        }

        public void SetWeatherOverlayOpacity(double opacity) => OpacityUpdates.Add(opacity);

        public void ClearWeatherOverlay()
        {
            if (Failure is not null) throw Failure;
            WeatherClears++;
        }
    }

    private static WeatherOverlayController New(IWeatherLayer weather, FakeSettings settings) =>
        new(new FakeMapLayers(MapLayers.Silent with { Weather = weather }), settings);

    [Test]
    public async Task Toggle_On_Pushes_Tile_Url_With_Persisted_Opacity()
    {
        var js = new FakeWeather();
        var settings = new FakeSettings { WeatherOverlayOpacity = 0.6 };
        var ctrl = New(js, settings);

        ctrl.Toggle(true);

        await Assert.That(js.WeatherSets.Count).IsEqualTo(1);
        await Assert.That(js.WeatherSets[0].opacity).IsEqualTo(0.6);
        await Assert.That(js.WeatherSets[0].url).Contains("rainviewer");
        await Assert.That(ctrl.Visible).IsTrue();
    }

    [Test]
    public async Task Toggle_Off_Clears_Layer()
    {
        var js = new FakeWeather();
        var ctrl = New(js, new FakeSettings());
        ctrl.Toggle(true);

        ctrl.Toggle(false);

        await Assert.That(js.WeatherClears).IsEqualTo(1);
        await Assert.That(ctrl.Visible).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Toggle_That_Fails_Leaves_The_State_As_The_Chart_Has_It(bool enabled)
    {
        var js = new FakeWeather();
        var ctrl = New(js, new FakeSettings());
        ctrl.Toggle(!enabled);
        js.Failure = new InvalidOperationException("no chart");

        await Assert.That(() => ctrl.Toggle(enabled)).Throws<InvalidOperationException>();
        await Assert.That(ctrl.Visible).IsEqualTo(!enabled);

        js.Failure = null;
        ctrl.Toggle(enabled);
        await Assert.That(ctrl.Visible).IsEqualTo(enabled);
    }

    [Test]
    public async Task Preview_When_Hidden_Is_A_No_Op()
    {
        // Slider preview should never push when the overlay is off -
        // there's no layer to update.
        var js = new FakeWeather();
        var ctrl = New(js, new FakeSettings());

        ctrl.PreviewOpacity(75);

        await Assert.That(js.OpacityUpdates).IsEmpty();
    }

    [Test]
    public async Task Preview_When_Visible_Pushes_Without_Persisting()
    {
        // Slider drag tick: live update only. Persistence happens on
        // CommitOpacityAsync; the FakeSettings test double records
        // SetWeatherOverlayOpacityAsync calls via the property setter.
        var js = new FakeWeather();
        var settings = new FakeSettings { WeatherOverlayOpacity = 0.5 };
        var ctrl = New(js, settings);
        ctrl.Toggle(true);

        ctrl.PreviewOpacity(75);

        await Assert.That(js.OpacityUpdates).IsEquivalentTo([0.75]);
        // Persisted value still the original 0.5.
        await Assert.That(settings.WeatherOverlayOpacity).IsEqualTo(0.5);
    }

    [Test]
    public async Task Commit_Persists_Final_Value()
    {
        var js = new FakeWeather();
        var settings = new FakeSettings { WeatherOverlayOpacity = 0.5 };
        var ctrl = New(js, settings);

        await ctrl.CommitOpacityAsync(80);

        await Assert.That(settings.WeatherOverlayOpacity).IsEqualTo(0.8);
    }
}
