using System.Net;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Places;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Settings;
using OnaPlotter.Services.Startup;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests.Startup;

/// <summary>
/// The app's services as the browser host builds them, over what the host
/// brings (<see cref="OnaServiceCollectionExtensions.AddOnaServices"/>).
/// </summary>
public class OnaServicesTests
{
    private const string Server = "boat.local";

    /// <summary>One launch of the app; a service of
    /// <paramref name="fakes"/> stands in for the app's own.</summary>
    private sealed class Launch : IAsyncDisposable
    {
        private readonly BunitContext _browser = new();
        private readonly ServiceProvider _root;
        private readonly AsyncServiceScope _scope;

        public Launch(Action<IServiceCollection>? fakes = null)
        {
            _browser.JSInterop.Mode = JSRuntimeMode.Loose;
            Registered.AddLogging();
            Registered.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            Registered.AddSingleton<NavigationManager>(new FakeNav($"http://{Server}/"));
            Registered.AddSingleton<IJSRuntime>(_browser.JSInterop.JSRuntime);
            Registered.AddOnaServices();
            Time.SetLocalTimeZone(TimeZoneInfo.Utc);
            Registered.AddSingleton<TimeProvider>(Time);
            fakes?.Invoke(Registered);
            _root = Registered.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            _scope = _root.CreateAsyncScope();
        }

        public ServiceCollection Registered { get; } = [];
        public FakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public IServiceProvider Services => _scope.ServiceProvider;
        public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

        public void SetSpeed(double ms) => Get<SignalkClient>().ProcessMessage(
            FormattableString.Invariant(
                $$"""{"context":"vessels.self","updates":[{"values":[{"path":"navigation.speedOverGround","value":{{ms}}}]}]}"""));

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _root.DisposeAsync();
            await _browser.DisposeAsync();
        }
    }

    [Test]
    public async Task EveryRegisteredService_CanBeBuilt()
    {
        await using var app = new Launch();

        // An open generic is of the host's logging and options.
        foreach (var type in app.Registered.Select(d => d.ServiceType).Distinct().Where(t => !t.IsGenericTypeDefinition))
        {
            await Assert.That(app.Services.GetServices(type)).DoesNotContain((object?)null).Because(type.ToString());
        }
    }

    [Test]
    public async Task TheAppsClock_GuardsItsTimers()
    {
        await using var app = new Launch();

        // The last one is the test's.
        await Assert.That(app.Services.GetServices<TimeProvider>().First()).IsTypeOf<GuardedTimeProvider>();
    }

    [Test]
    [Arguments(typeof(IMapDisplaySettings), typeof(IAppSettings))]
    [Arguments(typeof(INavPreferences), typeof(IAppSettings))]
    [Arguments(typeof(IChartSettings), typeof(IAppSettings))]
    [Arguments(typeof(IMarinePoiSettings), typeof(IAppSettings))]
    [Arguments(typeof(IServerSettings), typeof(IAppSettings))]
    [Arguments(typeof(IVectorBaseSettings), typeof(IAppSettings))]
    [Arguments(typeof(IUnitPreferences), typeof(UnitPreferences))]
    [Arguments(typeof(ISignalkClient), typeof(SignalkClient))]
    [Arguments(typeof(IRegionStore), typeof(ResourceStore))]
    [Arguments(typeof(IWaypointCache), typeof(ResourceStore))]
    [Arguments(typeof(IPublishedAlarmTracker), typeof(PublishedAlarmTracker))]
    [Arguments(typeof(IRadarOverlayHost), typeof(RadarOverlayHost))]
    [Arguments(typeof(IMapSessionHolder), typeof(MapSessionHolder))]
    [Arguments(typeof(IConfirmationService), typeof(ConfirmationService))]
    [Arguments(typeof(IPendingQuestion), typeof(ConfirmationService))]
    public async Task ANarrowView_IsTheOneInstanceBehindIt(Type view, Type owner)
    {
        await using var app = new Launch();

        await Assert.That(app.Services.GetRequiredService(view))
            .IsSameReferenceAs(app.Services.GetRequiredService(owner));
    }

    [Test]
    public async Task AServerThatDoesNotAnswer_IsGivenUpAfter8Seconds()
    {
        await using var app = new Launch();

        await Assert.That(app.Get<HttpClient>().Timeout).IsEqualTo(TimeSpan.FromSeconds(8));
    }

    [Test]
    public async Task OutsideTheBrowser_ThePageIsNeverHidden()
    {
        await using var app = new Launch();
        var heard = false;

        using (app.Get<IPageVisibility>().Watch(_ => heard = true))
        {
            await Assert.That(heard).IsFalse();
        }
    }

    private const string RouteHref = "/resources/routes/r1";

    private static Launch OnARoute()
    {
        var routes = new FakeRouteApi();
        // The first waypoint is 0.1 degree, 11.1 km, ahead.
        routes.CoordsByHref[RouteHref] = [[54.0, 11.0], [54.1, 11.0]];
        var app = new Launch(s =>
        {
            s.AddSingleton<IRouteApi>(routes);
            s.AddSingleton<IWeatherApi>(new FakeWeatherApi());
        });
        var boat = app.Get<NavigationData>();
        boat.ApplyPosition(53.9, 11.0);
        boat.ApplyString("navigation.course.activeRoute.href", RouteHref);
        boat.Apply("navigation.course.activeRoute.pointIndex", 0);
        boat.ApplyCourseNextPointPosition(54.0, 11.0);
        return app;
    }

    [Test]
    public async Task AnEditOfTheActiveRoute_DropsItsForecast()
    {
        await using var app = OnARoute();
        var forecast = app.Get<RouteForecastService>();
        await forecast.TickAsync(mayFetch: true, CancellationToken.None);
        await Assert.That(forecast.Legs.Count).IsEqualTo(2);

        app.Get<SignalkClient>().ProcessMessage("""
            {"context":"vessels.self","updates":[{"values":[{"path":"resources.routes.r1","value":
            {"name":"Home","feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString",
            "coordinates":[[11.0,54.0],[11.0,54.05],[11.0,54.1]]}}}}]}]}
            """);

        await Assert.That(forecast.Legs).IsEmpty();
    }

    [Test]
    public async Task ForecastTimes_AssumeTheMeanSpeed_AndTheLiveOneUntilThereIsAMean()
    {
        const double metersToNext = 11_120;
        await using var app = OnARoute();
        var forecast = app.Get<RouteForecastService>();
        app.Get<INavigationAverages>();

        app.SetSpeed(4);
        await forecast.TickAsync(mayFetch: false, CancellationToken.None);
        await Assert.That(SecondsToNext()).IsEqualTo(metersToNext / 4).Within(5);

        // A minute at 4 m/s, then a gust: the 30 s mean hardly moves.
        for (int s = 0; s < 60; s++)
        {
            app.Time.Advance(TimeSpan.FromSeconds(1));
            app.Get<NavigationData>().ApplyPosition(53.9, 11.0);
            app.SetSpeed(4);
        }
        app.Time.Advance(TimeSpan.FromSeconds(1));
        app.SetSpeed(8);
        await forecast.TickAsync(mayFetch: false, CancellationToken.None);
        await Assert.That(SecondsToNext()).IsEqualTo(metersToNext / 4).Within(120);

        double SecondsToNext() =>
            (forecast.Legs[0].EtaUtc!.Value - app.Time.GetUtcNow().UtcDateTime).TotalSeconds;
    }

    /// <summary>The geocoders: Photon knows one place unless
    /// <see cref="PhotonFindsNothing"/>, Nominatim none. The boat's server,
    /// asked for the own places, has none either.</summary>
    private sealed class Geocoders
    {
        public bool PhotonFindsNothing { get; init; }
        public List<Uri> Asked { get; } = [];

        public HttpClient Client() => ApiTestHelpers.JsonClient(request =>
        {
            var url = request.RequestUri!;
            if (url.Host == Server) return "{}";
            Asked.Add(url);
            return url.Host != "photon.komoot.io" ? "[]"
                : PhotonFindsNothing ? """{"features":[]}"""
                : """
                  {"features":[{"geometry":{"type":"Point","coordinates":[11.0,54.0]},"properties":{"name":"Marina"}}]}
                  """;
        });
    }

    private static Launch WithSearch(Geocoders geocoders) => new(s =>
    {
        s.AddSingleton(geocoders.Client());
        s.AddSingleton<IKeyValueStore>(new InMemoryKv());
    });

    private static async Task<IReadOnlyList<PlaceResult>> Search(Launch app)
    {
        IReadOnlyList<PlaceResult> last = [];
        await foreach (var step in app.Get<MergedPlaceSearchService>().SearchStepsAsync("marina")) last = step;
        return last;
    }

    [Test]
    public async Task PlaceSearch_AsksNearTheBoat_AndAgainOnceItIsFarAway()
    {
        var geocoders = new Geocoders();
        await using var app = WithSearch(geocoders);
        var boat = app.Get<NavigationData>();

        boat.ApplyPosition(54.5, 11.25);
        await Assert.That((await Search(app)).Single().Name).IsEqualTo("Marina");
        await Search(app);
        await Assert.That(geocoders.Asked.Count).IsEqualTo(1).Because("the answer still holds here");

        boat.ApplyPosition(43.0, 5.5);
        await Search(app);

        await Assert.That(geocoders.Asked.Count).IsEqualTo(2);
        await Assert.That(geocoders.Asked[0].Query).EndsWith("&lat=54.5&lon=11.25");
        await Assert.That(geocoders.Asked[1].Query).EndsWith("&lat=43&lon=5.5");
    }

    [Test]
    public async Task PlaceSearch_WithoutAFix_NamesNoPosition()
    {
        var geocoders = new Geocoders();
        await using var app = WithSearch(geocoders);

        await Search(app);

        await Assert.That(geocoders.Asked.Single().Query).DoesNotContain("&lat=");
    }

    [Test]
    public async Task PlaceSearch_AsksNominatim_WhenPhotonFindsNothing()
    {
        var geocoders = new Geocoders { PhotonFindsNothing = true };
        await using var app = WithSearch(geocoders);

        await Search(app);

        await Assert.That(string.Join(",", geocoders.Asked.Select(u => u.Host)))
            .IsEqualTo("photon.komoot.io,nominatim.openstreetmap.org");
    }

    [Test]
    public async Task AStopTheServerDoesNotConfirm_IsToldInAToast()
    {
        await using var app = new Launch(s =>
            s.AddSingleton(ApiTestHelpers.MockClient(_ => new HttpResponseMessage(HttpStatusCode.OK))));
        app.Get<NavigationData>().ApplyCourseNextPointPosition(54.0, 11.0);
        app.Get<SignalkClient>().MarkConnectionOpened();

        await app.Get<StopNavigationFlow>().RequestStopAsync();
        app.Time.Advance(StopNavigationFlow.StopTimeout + TimeSpan.FromSeconds(1));

        await Assert.That(app.Get<IToastService>().Active.Select(t => t.Message))
            .Contains(StopNavigationFlow.StopNotConfirmedWarning);
    }
}
