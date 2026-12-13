namespace OnaPlotter.Models;

/// <summary>
/// One record of a SignalK Weather API point forecast
/// (<c>/signalk/v2/api/weather/forecasts/point</c>), flattened from the
/// wire's <c>outside</c> / <c>wind</c> / <c>water</c> groups: the values
/// a sailor plans with (wind, pressure, rain, sea). SI units as on the
/// wire: m/s, radians (wind and waves FROM, true), Pa, m, s. Every value
/// is optional: providers fill different subsets (open-meteo has no
/// precipitation, openweather and GRIB no waves) and may send JSON
/// <c>null</c>.
/// </summary>
public sealed record WeatherPoint(
    DateTime TimeUtc,
    double? WindSpeedMs = null,
    double? WindDirectionRad = null,
    double? GustMs = null,
    double? PressurePa = null,
    WeatherTendency? PressureTendency = null,
    double? PrecipitationM = null,
    double? WaveHeightM = null,
    double? WavePeriodS = null,
    double? WaveDirectionRad = null,
    double? SwellHeightM = null,
    double? SwellPeriodS = null,
    double? SwellDirectionRad = null);

/// <summary>
/// One weather warning from <c>/signalk/v2/api/weather/warnings</c>. The
/// wire carries free text only (no severity, no id), so <see cref="Key"/>
/// is derived from the content and identifies the warning across polls
/// (dismiss latch, snooze, banner identity).
/// </summary>
/// <param name="StartUtc">Null when the provider sent no parseable start.</param>
/// <param name="EndUtc">Null when the provider sent no parseable end. May
/// equal <see cref="StartUtc"/> (signalk-openweather-provider builds both
/// from the alert's start); consumers treat an end at or before the start
/// as unknown.</param>
public sealed record WeatherWarning(
    DateTime? StartUtc,
    DateTime? EndUtc,
    string? Type,
    string? Details,
    string? Source,
    string Key);

/// <summary>A registered Weather API provider plugin, from
/// <c>/signalk/v2/api/weather/_providers</c>. <see cref="Id"/> is the
/// plugin id; only <see cref="Name"/> is shown.</summary>
public sealed record WeatherProvider(string Id, string Name, bool IsDefault);

/// <summary>Pressure trend over the next hours.</summary>
public enum WeatherTendency
{
    Steady,
    Rising,
    Falling,
}

/// <summary>Whether this server can answer weather requests.</summary>
public enum WeatherAvailability
{
    /// <summary>Not probed yet (or the probe has not answered).</summary>
    Unknown,
    /// <summary>The server predates the Weather API (404 on
    /// <c>_providers</c>).</summary>
    NoWeatherApi,
    /// <summary>The Weather API exists but no provider plugin is
    /// registered (<c>_providers</c> answers <c>{}</c>).</summary>
    NoProvider,
    Available,
}

/// <summary>Why a Weather API request failed, as far as the poller and
/// the UI need to tell apart. See <c>WeatherApi.ClassifyFailure</c>.</summary>
public enum WeatherFailure
{
    /// <summary>400 "No providers registered!" / "Default provider not
    /// found!": the provider plugin went away.</summary>
    NoProvider,
    /// <summary>Any other 400: the provider plugin threw. Providers do
    /// that for methods they don't implement (open-meteo warnings) and
    /// for upstream outages alike.</summary>
    ProviderError,
    /// <summary>404: the server has no Weather API.</summary>
    ServerTooOld,
    /// <summary>401 / 403: the server's read policy wants a login.</summary>
    Auth,
    /// <summary>5xx, transport failure or timeout.</summary>
    Transient,
}

/// <summary>
/// A point forecast for one position, as fetched at
/// <see cref="FetchedUtc"/>. <see cref="Points"/> is sorted by time.
/// </summary>
public sealed record WeatherPointForecast(
    double Latitude,
    double Longitude,
    DateTime FetchedUtc,
    IReadOnlyList<WeatherPoint> Points)
{
    // Value equality over the points too (a record compares the list by
    // reference), so a refetch returning the same forecast is no change.
    public bool Equals(WeatherPointForecast? other) =>
        other is not null
        && Latitude.Equals(other.Latitude)
        && Longitude.Equals(other.Longitude)
        && FetchedUtc == other.FetchedUtc
        && Points.SequenceEqual(other.Points);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Latitude);
        hash.Add(Longitude);
        hash.Add(FetchedUtc);
        foreach (var p in Points) hash.Add(p);
        return hash.ToHashCode();
    }
}
