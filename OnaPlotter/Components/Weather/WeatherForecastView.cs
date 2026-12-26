using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Weather;

/// <summary>What a weather forecast card shows instead of, or with, rows.</summary>
public enum WeatherCardState
{
    /// <summary>The server has no provider plugin or no Weather API.</summary>
    NoProvider,
    /// <summary>A provider is there; the first forecast hasn't landed.</summary>
    Loading,
    /// <summary>The server wants a login before it serves weather.</summary>
    NeedsLogin,
    /// <summary>Fetching failed and no forecast is held.</summary>
    Unavailable,
    /// <summary>A forecast is held but has nothing from now on.</summary>
    Empty,
    Ok,
}

/// <summary>One forecast row, already formatted.</summary>
/// <param name="Wind">Whole units of the view's speed.</param>
/// <param name="WindFromDeg">Direction the wind blows from, whole
/// degrees, for the arrow; null when unknown.</param>
/// <param name="GustClass">"", "wx-strong" or "wx-gale".</param>
public sealed record WeatherForecastRow(
    string Time,
    string Wind,
    int? WindFromDeg,
    string Gust,
    string GustClass,
    string Pressure,
    string Waves,
    string Precip);

/// <summary>
/// Everything <see cref="WeatherForecastCard"/> renders, decided here so
/// the card stays a pure template and the decisions are unit-tested.
/// </summary>
/// <param name="Summary">One line for a collapsed card: the first row's
/// wind and the pressure with its tendency, e.g. "14 kn 230°T g20 · ↘ 1013 hPa".
/// Null without rows.</param>
/// <param name="Message">State text for a card without rows, or the
/// "offline" note above held rows; null when there is nothing to say.</param>
/// <param name="Footer">Provider and fetch time, e.g. "OpenMeteo · 14:20".</param>
/// <param name="Units">What the rows are in, for the column heads.</param>
public sealed record WeatherForecastView(
    string Title,
    WeatherCardState State,
    IReadOnlyList<WeatherForecastRow> Rows,
    bool ShowWaves,
    bool ShowPrecip,
    string? Summary,
    string? Message,
    string? Footer,
    UnitSystem Units)
{
    // Value equality over the rows too, so an unchanged view skips a render.
    public bool Equals(WeatherForecastView? other) =>
        other is not null
        && Title == other.Title && State == other.State
        && ShowWaves == other.ShowWaves && ShowPrecip == other.ShowPrecip
        && Summary == other.Summary && Message == other.Message && Footer == other.Footer
        && Units == other.Units
        && Rows.SequenceEqual(other.Rows);

    public override int GetHashCode() => HashCode.Combine(Title, State, Summary, Message, Footer, Rows.Count);

    /// <summary>Records older than this before now still count as "now":
    /// the hourly record that started at 13:00 is the 13:20 forecast.</summary>
    internal static readonly TimeSpan CurrentSlack = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Builds the view for a forecast (or the lack of one).
    /// <paramref name="step"/> spaces the rows ("3-hourly"),
    /// <paramref name="maxRows"/> caps them.
    /// </summary>
    public static WeatherForecastView Build(
        string title,
        WeatherAvailability availability,
        string? providerName,
        WeatherPointForecast? forecast,
        WeatherFailure? failure,
        string? failureMessage,
        DateTime nowUtc,
        TimeZoneInfo zone,
        UnitSystem units,
        int maxRows,
        TimeSpan step)
    {
        WeatherForecastView Bare(WeatherCardState state, string message) =>
            new(title, state, [], false, false, null, message, null, units);

        switch (availability)
        {
            case WeatherAvailability.NoProvider:
                return Bare(WeatherCardState.NoProvider, "No weather provider plugin on the SignalK server.");
            case WeatherAvailability.NoWeatherApi:
                return Bare(WeatherCardState.NoProvider, "The SignalK server has no Weather API (needs 2.10 or later).");
        }
        if (failure == WeatherFailure.Auth)
            return Bare(WeatherCardState.NeedsLogin, "Log in to SignalK to read the forecast.");
        if (forecast is null)
        {
            return failure is null
                ? Bare(WeatherCardState.Loading, "Loading forecast…")
                : Bare(WeatherCardState.Unavailable, "Forecast unavailable" + (failureMessage is { Length: > 0 } m ? $": {m}" : "."));
        }

        var picked = PickRows(forecast.Points, nowUtc, step, maxRows);
        string footer = string.Join(" · ",
            new[] { providerName, WeatherFormat.Clock(forecast.FetchedUtc, nowUtc, zone) }.Where(s => !string.IsNullOrEmpty(s)));
        if (picked.Count == 0)
            return new(title, WeatherCardState.Empty, [], false, false, null, "No forecast for the coming hours.", footer, units);

        var rows = picked.Select(p => Row(p, nowUtc, zone, units)).ToList();
        string? message = failure is null ? null : $"Offline, forecast from {WeatherFormat.Clock(forecast.FetchedUtc, nowUtc, zone)}";
        return new(
            title,
            WeatherCardState.Ok,
            rows,
            ShowWaves: rows.Any(r => r.Waves.Length > 0),
            ShowPrecip: picked.Any(p => p.PrecipitationM is not null),
            Summary: SummaryLine(picked[0], forecast.Points, units),
            Message: message,
            Footer: footer,
            Units: units);
    }

    /// <summary>
    /// The records to show: the current one (started up to
    /// <see cref="CurrentSlack"/> ago), then the first record at least
    /// <paramref name="step"/> after the previous pick, up to
    /// <paramref name="maxRows"/>.
    /// <code>
    /// hourly 12:00..23:00, now 12:20, step 3 h, max 3 -> 12:00, 15:00, 18:00
    /// </code>
    /// </summary>
    internal static IReadOnlyList<WeatherPoint> PickRows(
        IReadOnlyList<WeatherPoint> points, DateTime nowUtc, TimeSpan step, int maxRows)
    {
        var picked = new List<WeatherPoint>(maxRows);
        DateTime earliest = nowUtc - CurrentSlack;
        foreach (var p in points)
        {
            if (picked.Count >= maxRows) break;
            if (p.TimeUtc < earliest) continue;
            if (picked.Count > 0 && p.TimeUtc - picked[^1].TimeUtc < step) continue;
            picked.Add(p);
        }
        return picked;
    }

    private static WeatherForecastRow Row(WeatherPoint p, DateTime nowUtc, TimeZoneInfo zone, UnitSystem units) => new(
        Time: WeatherFormat.Clock(p.TimeUtc, nowUtc, zone),
        Wind: WeatherFormat.Wind(p.WindSpeedMs, units),
        WindFromDeg: Format.WholeDegrees(p.WindDirectionRad),
        Gust: WeatherFormat.Gust(p.GustMs, p.WindSpeedMs, units),
        GustClass: WeatherFormat.GustClass(p.GustMs, p.WindSpeedMs, units),
        Pressure: units.Pressure.Text(p.PressurePa),
        Waves: WeatherFormat.Waves(p, units),
        Precip: WeatherFormat.Precip(p.PrecipitationM));

    // "14 kn 230°T g20 · ↘ 1013 hPa"; the pressure part is dropped without
    // pressure. A no-break space before the "·": where the HUD lets the
    // summary wrap (a short phone), the line can only break after it, so
    // the dot trails the wind ("14 kn 230°T g20 ·" over "↘ 1013 hPa") and
    // each line starts with a reading, the arrow first on the pressure's.
    private static string SummaryLine(WeatherPoint first, IReadOnlyList<WeatherPoint> all, UnitSystem units)
    {
        string wind = WeatherFormat.WindSummary(first, units);
        if (first.PressurePa is not double pa || !double.IsFinite(pa)) return wind;
        return $"{wind}\u00A0· {WeatherFormat.PressureSummary(pa, WeatherFormat.Tendency(all, first.TimeUtc), units)}";
    }
}
