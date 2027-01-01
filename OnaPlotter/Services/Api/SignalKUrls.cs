namespace OnaPlotter.Services.Api;

/// <summary>
/// All SignalK server URL paths and ID-based URL builders, in one place.
/// Paths are relative; combine with <see cref="ISignalKBaseUrl"/> for a full URL.
/// Route and waypoint IDs are URL-encoded to handle any characters safely.
/// </summary>
public static class SignalKUrls
{
    public const string StreamPath = "/signalk/v1/stream";
    public const string SelfVesselPath = "/signalk/v1/api/vessels/self";

    public const string LoginPath = "/signalk/v1/auth/login";
    public const string LogoutPath = "/signalk/v1/auth/logout";
    /// <summary>Whether the caller is signed in. Not in the Signal K
    /// specification: signalk-server's own, at the origin and never under
    /// a webapp's mount.</summary>
    public const string LoginStatusPath = "/skServer/loginStatus";

    /// <summary>One value of this vessel in the data model:
    /// <c>communication.callsignVhf</c> is read at
    /// <c>.../vessels/self/communication/callsignVhf</c>.</summary>
    public static string SelfValue(string path) => $"{SelfVesselPath}/{path.Replace('.', '/')}";

    /// <summary>The unit preset for everybody, whoever asks.</summary>
    public const string ActiveUnitPreferencesPath = "/signalk/v1/unitpreferences/active";
    /// <summary>The signed-in user's own choice of preset.</summary>
    public const string UserUnitPreferencesPath = "/signalk/v1/applicationData/user/unitpreferences/1.0.0";
    /// <summary>One unit preset, shipped or custom.</summary>
    public static string UnitPreset(string name) =>
        "/signalk/v1/unitpreferences/presets/" + Uri.EscapeDataString(name);

    /// <summary>The charts of every chart plugin on the server.</summary>
    public const string ChartsPath = "/signalk/v2/api/resources/charts";
    /// <summary>The charts of one chart plugin, the first to claim the path:
    /// for a server or a plugin without <see cref="ChartsPath"/>.</summary>
    public const string ChartsV1Path = "/signalk/v1/api/resources/charts";
    public const string RoutesPath = "/signalk/v2/api/resources/routes";
    public const string WaypointsPath = "/signalk/v2/api/resources/waypoints";
    public const string NotesPath = "/signalk/v2/api/resources/notes";
    public const string RegionsPath = "/signalk/v2/api/resources/regions";
    /// <summary>Coming tide extremes (signalk-tides, signalk-tides-api):
    /// <c>{datum, units, station: {id, name, ...}, extremes: [...]}</c>,
    /// one object rather than the usual id-keyed map.</summary>
    public const string TidesPath = "/signalk/v2/api/resources/tides";
    /// <summary>v2 History API values endpoint (signalk-parquet,
    /// signalk-to-influxdb2). Answers path-value queries over an
    /// arbitrary time window with optional aggregation; we use it
    /// as the primary source for the History page because it's
    /// resolution-tunable (the /resources/tracks endpoint returns
    /// whatever cadence the recorder used) and gives us a clean
    /// [timestamp, value] stream to drive the playback slider.
    ///
    /// Canonical shape:
    ///   GET /signalk/v2/api/history/values
    ///     ?paths=navigation.position
    ///     &amp;duration=PT1H              (ISO 8601)
    ///     &amp;resolution=30s
    ///
    /// Response:
    ///   {
    ///     "context": "vessels.urn:mrn:...",
    ///     "range": { "from": "...", "to": "..." },
    ///     "values": [{ "path": "navigation.position", "method": "first" }],
    ///     "data": [[ "2026-04-23T14:43:48Z", [-76.82, 24.59] ], ...]
    ///   }
    ///
    /// Position values are [lon, lat] (GeoJSON order); caller flips
    /// to [lat, lon].
    /// </summary>
    public const string HistoryValuesPath = "/signalk/v2/api/history/values";

    // Course paths MUST include /vessels/self/ per the SignalK v2
    // Course API spec. Without the prefix the server returns 404 on
    // every call (Set Destination, Set Active Route, Set Point
    // Index, Clear), so auto-advance never flips legs.
    public const string CoursePath = "/signalk/v2/api/vessels/self/navigation/course";
    public const string CourseDestinationPath = "/signalk/v2/api/vessels/self/navigation/course/destination";
    public const string CourseActiveRoutePath = "/signalk/v2/api/vessels/self/navigation/course/activeRoute";
    // Absolute jump to a leg index. Body is {value: N} with N the 0-based
    // pointIndex. Used by the "tap a WP on the polyline to skip to it"
    // gesture; lighter than re-PUTting the whole activeRoute because
    // the server only has to flip the leg, not re-resolve the route
    // href.
    public const string CourseActiveRoutePointIndexPath = "/signalk/v2/api/vessels/self/navigation/course/activeRoute/pointIndex";
    /// <summary>PUT without a body: the current leg starts where the boat is
    /// now.</summary>
    public const string CourseRestartPath = "/signalk/v2/api/vessels/self/navigation/course/restart";
    /// <summary>PUT <c>{"value": mode}</c>: when the server moves a route on
    /// by itself. 404 on a server without the setting.</summary>
    public const string CourseAutoAdvancePath = "/signalk/v2/api/vessels/self/navigation/course/autoAdvance";

    /// <summary>Anchor v2.0.0+ standard SK PUT handler endpoints. PUT
    /// <c>navigation.anchor.position</c> with
    /// <c>{value: {latitude, longitude, altitude}}</c> drops; PUT with
    /// <c>{value: null}</c> raises. PUT
    /// <c>navigation.anchor.maxRadius</c> with <c>{value: meters}</c>
    /// arms the alarm circle. v1.x of the plugin doesn't register
    /// these handlers and returns 405 / 404; the helm flow toasts
    /// "v2.0.0+ required" rather than silently retrying.
    /// <para>v1 path prefix per the plugin's v2 docs (the plugin
    /// emits PUT examples on v1, even though resource APIs use v2).</para></summary>
    public const string AnchorPositionPath = "/signalk/v1/api/vessels/self/navigation/anchor/position";
    public const string AnchorMaxRadiusPath = "/signalk/v1/api/vessels/self/navigation/anchor/maxRadius";

    /// <summary>Plugin-specific drop endpoint. Empty JSON body sets
    /// the anchor position from the current GPS without committing
    /// a radius - the helm's preferred two-step flow (drop now,
    /// pick radius after backing down). The standard SK PUT path
    /// (<see cref="AnchorPositionPath"/>) also works but the plugin
    /// flow matches the plugin's admin UI behaviour exactly +
    /// keeps the lat/lon read centralised in the plugin (no client
    /// guess against a possibly-stale GPS sample).</summary>
    public const string AnchorAlarmDropAnchorPath = "/plugins/anchoralarm/dropAnchor";

    /// <summary>Signal K Collision Alerts plugin pause switch. PUT
    /// <c>{value: 1}</c> pauses its alarms for the plugin's configured
    /// minutes, <c>{value: 0}</c> resumes; any other value is a 400.</summary>
    public const string CollisionAlertsPausedPath = "/signalk/v1/api/vessels/self/navigation/collisionAlerts/paused";

    /// <summary>The pilots a provider plugin has told the server of, by id;
    /// <c>{}</c> without one.</summary>
    public const string AutopilotsPath = "/signalk/v2/api/vessels/self/autopilots";

    // The pilot the server takes for the default one, whichever plugin has it.
    private const string DefaultAutopilotPath = AutopilotsPath + "/_default";
    /// <summary>PUT <c>{"value": state}</c>, with a state the pilot's plugin
    /// names.</summary>
    public const string AutopilotStatePath = DefaultAutopilotPath + "/state";
    /// <summary>PUT <c>{"value": angle, "units": "rad"}</c>: turns the target by
    /// the angle, to starboard when positive.</summary>
    public const string AutopilotAdjustHeadingPath = DefaultAutopilotPath + "/target/adjust";

    /// <summary>Root of the Radar API (3.4.0). Discovery + per-device
    /// state / capabilities / controls live as children. Spoke data is
    /// on a separate WebSocket per radar, reached by convention at
    /// <see cref="RadarSpokeWs"/>.</summary>
    public const string RadarsPath = "/signalk/v2/api/vessels/self/radars";

    public static string Radar(string id) => $"{RadarsPath}/{Uri.EscapeDataString(id)}";

    /// <summary>Live status (off / standby / transmit / warming) plus
    /// the current value of every control. The radar list itself only
    /// names each device.</summary>
    public static string RadarState(string id) => $"{Radar(id)}/state";
    public static string RadarCapabilities(string id) => $"{Radar(id)}/capabilities";
    public static string RadarControls(string id) => $"{Radar(id)}/controls";
    public static string RadarControl(string id, string controlId) =>
        $"{RadarControls(id)}/{Uri.EscapeDataString(controlId)}";

    /// <summary>SignalK v2 notifications API root. Available on
    /// signalk-server ≥ 2.21.0. Lists every active notification (id +
    /// state + status) and supports POST raise / DELETE clear / per-id
    /// silence + acknowledge actions. We use it for cross-plotter
    /// alarm sync: one helm acknowledges, every plotter sees the ack
    /// via the next delta echo.</summary>
    public const string NotificationsPath = "/signalk/v2/api/notifications";

    /// <summary>POST /{id}/acknowledge - mark a server notification
    /// acknowledged. Server re-emits the delta with
    /// <c>status.acknowledged = true</c> so every connected plotter
    /// drops its banner in lock-step.</summary>
    public static string NotificationAcknowledge(string id) =>
        $"{NotificationsPath}/{Uri.EscapeDataString(id)}/acknowledge";

    /// <summary>POST /{id}/silence - hide the audible portion of a
    /// notification while leaving its visual state intact. Useful for
    /// "I see it, stop the klaxon" without clearing the underlying
    /// condition.</summary>
    public static string NotificationSilence(string id) =>
        $"{NotificationsPath}/{Uri.EscapeDataString(id)}/silence";

    /// <summary>DELETE /{id} - clear a server notification (state
    /// transitions to <c>normal</c> and the entry is GC'd from the
    /// server's in-memory map after 60 s). Used by the "publish
    /// plotter alarms" flow when the underlying client-side rule
    /// stops firing.</summary>
    public static string NotificationById(string id) =>
        $"{NotificationsPath}/{Uri.EscapeDataString(id)}";

    /// <summary>GET the value of a notification of this vessel in the
    /// data model. <paramref name="path"/> comes without
    /// <c>notifications.</c>.</summary>
    public static string SelfNotification(string path) =>
        $"{SelfVesselPath}/notifications/{Uri.EscapeDataString(path).Replace('.', '/')}";

    /// <summary>POST /mob - raise a Man Overboard safety alarm. The
    /// server generates the UUID; clients cannot inject one. Body is
    /// <c>{}</c> or <c>{ "message": "..." }</c>; response carries
    /// <c>{ state, id }</c>.</summary>
    public const string NotificationMobRaise = NotificationsPath + "/mob";

    /// <summary>REST API exposed by sbender9/signalk-buddylist-plugin.
    /// A 200 means the plugin is installed and running; 404 means it isn't.</summary>
    public const string BuddiesPath = "/signalk/v2/api/resources/buddies";

    public static string Buddy(string urn) => $"{BuddiesPath}/{Uri.EscapeDataString(urn)}";

    /// <summary>The currents of the signalk-tidal-currents plugin. Its
    /// <c>/plugins</c> mount needs an admin, this one a login that may
    /// read.</summary>
    public const string CurrentsGridPath = "/signalk/v2/api/currents/grid";

    /// <summary>The currents of an area at a time.
    /// <code>
    /// (54, 9.5, 54.6, 10.7), 12:00, 200 ->
    /// .../currents/grid?bbox=9.500000,54.000000,10.700000,54.600000&amp;time=2026-12-26T12:00:00Z&amp;maxPoints=200
    /// </code></summary>
    public static string CurrentsGrid(Engine.GeoBounds area, DateTime timeUtc, int maxPoints) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{CurrentsGridPath}?bbox={area.West:F6},{area.South:F6},{area.East:F6},{area.North:F6}&time={timeUtc:yyyy-MM-ddTHH:mm:ss}Z&maxPoints={maxPoints}");

    /// <summary>The plugin id of signalk-crows-nest, which provides points of
    /// interest as notes.</summary>
    public const string CrowsNestPluginId = "signalk-crows-nest";

    /// <summary>The ids of the note providers (server 2.12+):
    /// <c>["resources-provider", "signalk-crows-nest"]</c>.</summary>
    public const string NotesProvidersPath = NotesPath + "/_providers";

    /// <summary>The plugin's points of a box, which alone it is asked for, so
    /// that the helm's own notes stay out.
    /// <code>
    /// (south 50.7, west 170, north 50.9, east 190) ->
    /// .../notes?provider=signalk-crows-nest&amp;bbox=%5B170%2C50.7%2C-170%2C50.9%5D
    /// </code></summary>
    public static string CrowsNestPoints(Engine.GeoBounds box) =>
        $"{NotesPath}?provider={CrowsNestPluginId}&bbox=" + Uri.EscapeDataString(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"[{Utilities.ChartPosition.WithinHalfTurn(box.West):0.######},{box.South:0.######},{Utilities.ChartPosition.WithinHalfTurn(box.East):0.######},{box.North:0.######}]"));

    public static string CrowsNestPoint(string id) => $"{Note(id)}?provider={CrowsNestPluginId}";

    /// <summary>SignalK Weather API (server 2.10+) provider registry:
    /// <c>{"&lt;pluginId&gt;": {"name": "OpenMeteo", "isDefault": true}}</c>,
    /// <c>{}</c> when no provider plugin is installed, 404 on a server
    /// without the Weather API.</summary>
    public const string WeatherProvidersPath = "/signalk/v2/api/weather/_providers";
    public const string WeatherPointForecastPath = "/signalk/v2/api/weather/forecasts/point";
    public const string WeatherWarningsPath = "/signalk/v2/api/weather/warnings";

    /// <summary>Hourly forecast records from the default provider at
    /// the position; <paramref name="count"/> is the provider's
    /// <c>maxCount</c> (hours for open-meteo).
    /// <c>(47.123456, -8.5, 36)</c> ->
    /// <c>.../forecasts/point?lat=47.12346&amp;lon=-8.50000&amp;count=36</c>.</summary>
    public static string WeatherPointForecast(double lat, double lon, int count) =>
        $"{WeatherPointForecastPath}?{WeatherLatLon(lat, lon)}&count={count.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>Warnings from the default provider at the position.</summary>
    public static string WeatherWarnings(double lat, double lon) =>
        $"{WeatherWarningsPath}?{WeatherLatLon(lat, lon)}";

    // Five decimals (~1 m) in the invariant culture: a de-CH locale must
    // not turn the separator into a comma the server reads as NaN.
    private static string WeatherLatLon(double lat, double lon) =>
        $"lat={lat.ToString("F5", System.Globalization.CultureInfo.InvariantCulture)}"
        + $"&lon={lon.ToString("F5", System.Globalization.CultureInfo.InvariantCulture)}";

    public static string Route(string id) => $"{RoutesPath}/{Uri.EscapeDataString(id)}";
    public static string Waypoint(string id) => $"{WaypointsPath}/{Uri.EscapeDataString(id)}";
    public static string Note(string id) => $"{NotesPath}/{Uri.EscapeDataString(id)}";
    public static string Region(string id) => $"{RegionsPath}/{Uri.EscapeDataString(id)}";

    /// <summary>
    /// Builds the WebSocket stream URL from a base http(s) URL.
    /// <c>subscribe=none</c> keeps the server from sending everything it has:
    /// the client asks over the open socket for what it wants.
    /// </summary>
    public static Uri StreamWs(string baseUrl) =>
        new($"{WsOrigin(new Uri(baseUrl))}{StreamPath}?subscribe=none");

    /// <summary>
    /// Builds the per-radar binary spoke WebSocket URL from a base
    /// http(s) URL. Radar API 3.4.0 puts no stream URL on a radar
    /// entry: the spoke socket is always
    /// <c>/signalk/v2/api/vessels/self/radars/{id}/spokes</c> on the
    /// host serving the radar list, and signalk-server upgrades only
    /// that path (the Mayara SK plugin feeds spokes through it).
    /// A session token rides along as <c>?token=</c> (see
    /// <see cref="AppendToken"/>).
    /// <para>Example: <c>("https://boat.local:443", "nav0231A")</c> ->
    /// <c>wss://boat.local/signalk/v2/api/vessels/self/radars/nav0231A/spokes</c>.</para>
    /// </summary>
    public static Uri RadarSpokeWs(string baseUrl, string radarId, string? token = null) =>
        AppendToken(new Uri($"{WsOrigin(new Uri(baseUrl))}{Radar(radarId)}/spokes"), token);

    // A browser refuses a plain socket on a page served over https.
    private static string WsScheme(Uri server) => server.Scheme == "https" ? "wss" : "ws";

    private static string WsOrigin(Uri server) => $"{WsScheme(server)}://{server.Host}:{server.Port}";

    /// <summary>
    /// Adds the Signal K session token to a WebSocket URL as the
    /// <c>token</c> query parameter, the only credential a browser
    /// WebSocket upgrade can carry across origins (signalk-server reads
    /// it on upgrade). Returns <paramref name="uri"/> unchanged when
    /// there is no token. The result holds a credential: never log it.
    /// <code>
    ///   (wss://boat.local/x/spokes, "ey.J")    -> wss://boat.local/x/spokes?token=ey.J
    ///   (wss://boat.local/x/spokes?a=1, "a b") -> wss://boat.local/x/spokes?a=1&amp;token=a%20b
    /// </code>
    /// </summary>
    public static Uri AppendToken(Uri uri, string? token)
    {
        if (string.IsNullOrEmpty(token)) return uri;
        string separator = string.IsNullOrEmpty(uri.Query) ? "?" : "&";
        return new Uri(uri.AbsoluteUri + separator + "token=" + Uri.EscapeDataString(token));
    }

    /// <summary>
    /// Validates that a server-supplied spoke WebSocket URL points at
    /// the expected SK origin (host, port and security match the Signal K
    /// base URL). A hostile or compromised plugin could otherwise
    /// hand the client an attacker-controlled URL and the browser
    /// would dutifully open it - exfiltration / SSRF-via-browser /
    /// pivoting onto LAN hosts the SK server itself can't reach.
    /// Returns true when the URL is safe to connect to.
    /// </summary>
    public static bool IsSpokeUrlOnSameOrigin(string candidate, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var u)) return false;
        var b = new Uri(baseUrl);
        return string.Equals(u.Host, b.Host, StringComparison.OrdinalIgnoreCase)
            && u.Port == b.Port
            && u.Scheme == WsScheme(b);
    }

    /// <summary>
    /// Extracts a resource UUID from a SignalK href. Accepts:
    ///   <c>"/resources/routes/{id}"</c>,
    ///   <c>"/signalk/v2/api/resources/routes/{id}"</c>,
    ///   or a bare <c>"{id}"</c>.
    /// <para>
    /// Canonicalises the result so a server emitting a query string,
    /// fragment, or trailing slash on the href doesn't break id-equality
    /// downstream. Without this, helm-tap-to-skip on the active route
    /// silently did nothing if the SK href ever grew a query suffix
    /// (server change or custom plugin) because <c>JumpToRouteWaypoint</c>
    /// compares against the bare-id form.
    /// </para>
    /// </summary>
    public static string ExtractRouteId(string href)
    {
        // A query or fragment goes first, whatever it holds.
        var path = href.Split('?', '#')[0];
        var id = path.Split("/resources/routes/")[^1];
        return id.EndsWith('/') ? id[..^1] : id;
    }
}
