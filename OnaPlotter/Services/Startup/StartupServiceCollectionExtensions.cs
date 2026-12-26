using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Services.Startup;

public static class StartupServiceCollectionExtensions
{
    /// <summary>
    /// Registers the app's startup as hosted services. Requires
    /// <c>UpdateChecker</c>, <c>AuthSession</c>, <c>SignalkClient</c>,
    /// <c>ISignalkClient</c>, <c>IAuthApi</c>, <c>ISignalKBaseUrl</c>, <c>TimeProvider</c>,
    /// <c>ResourceStore</c>, <c>IWeatherApi</c>, <c>PointForecastSource</c>,
    /// <c>WeatherForecastStore</c>, <c>RouteForecastService</c>,
    /// <c>VectorBaseMap</c>, <c>RouteRequests</c> and
    /// <c>UnitPreferences</c> to be
    /// registered as singletons.
    /// <para>
    /// Hosted services start sequentially in registration order, before
    /// first render; <c>StartAsync</c> must not block on network or
    /// throw. Add new startup work here, after the services it depends
    /// on.
    /// </para>
    /// </summary>
    public static IServiceCollection AddOnaStartup(this IServiceCollection services)
    {
        // Order is load-bearing: settings first (auto-login and the
        // WebSocket read them), then the connection, then the services
        // that rely on the connection being under way.
        services.AddSingleton<IAutoLogin>(sp => sp.GetRequiredService<Auth.AuthSession>());
        services.AddSingleton<ISocketStarter>(sp => sp.GetRequiredService<SignalkClient>());
        services.AddSingleton<IResourceRefresher>(sp => sp.GetRequiredService<Resources.ResourceStore>());
        services.AddHostedService<SettingsBootstrap>();
        services.AddHostedService<ConnectionBootstrap>();
        services.AddHostedService<SafetyBootstrap>();
        // Forwarder: MainLayout injects the same singleton.
        services.AddHostedService(sp => sp.GetRequiredService<UpdateChecker>());
        // The layout subscribes to these singletons' change events; the
        // timers run whether or not it is mounted. The login poller must
        // run after SettingsBootstrap.
        services.AddSingleton<StaleDataMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<StaleDataMonitor>());
        services.AddSingleton<Auth.LoginStatusPoller>();
        services.AddHostedService(sp => sp.GetRequiredService<Auth.LoginStatusPoller>());
        // Polls the server's weather provider; the HUD card, Dashboard and
        // WEATHER alarm read the store whichever page is mounted.
        services.AddSingleton<Weather.WeatherPoller>();
        services.AddHostedService(sp => sp.GetRequiredService<Weather.WeatherPoller>());
        // Asks for the vector base map's tile address while it is switched on,
        // so the address is known before the chart page needs it.
        services.AddHostedService(sp => sp.GetRequiredService<Map.VectorBaseMap>());
        // Clears up the temporary copies of routes that ended early.
        services.AddHostedService<Routes.TemporaryRouteSweeper>();
        // The units on screen, asked of the server on every connect.
        services.AddHostedService(sp => sp.GetRequiredService<UnitPreferences>());
        return services;
    }
}
