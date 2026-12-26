using System.Globalization;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map.Hud;

/// <summary>What <see cref="ForecastTimeBar"/> writes.</summary>
internal static class ForecastBarText
{
    /// <summary>
    /// The time shown, and how far ahead it is.
    /// <code>
    /// null -> "Now"
    /// Sat 14:00, at 11:10 -> "Sat 14:00, +3 h"    Sat 12:00, at 11:50 -> "Sat 12:00, +10 min"
    /// </code>
    /// </summary>
    public static string Time(DateTime? chosenUtc, DateTime nowUtc, TimeZoneInfo zone)
    {
        if (chosenUtc is not { } chosen) return "Now";
        var ahead = chosen - nowUtc;
        string distance = ahead < TimeSpan.FromHours(1)
            ? $"+{Math.Max(1, Math.Round(ahead.TotalMinutes)).ToString(CultureInfo.InvariantCulture)} min"
            : $"+{Math.Round(ahead.TotalHours).ToString(CultureInfo.InvariantCulture)} h";
        return $"{TimeZoneInfo.ConvertTimeFromUtc(chosen, zone).ToString("ddd HH:mm", CultureInfo.InvariantCulture)}, {distance}";
    }

    /// <summary>What a forecast is called.</summary>
    public static string Name(ForecastKind kind) => kind switch
    {
        ForecastKind.Wind => "Wind forecast",
        ForecastKind.Current => "Tidal current",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown forecast"),
    };

    /// <summary>What is wrong with a forecast on the chart; null when nothing
    /// is.</summary>
    public static string? Problem(ForecastKind kind, ForecastStatus status, DateTime nowUtc, TimeZoneInfo zone) => status.State switch
    {
        ForecastState.Stale when status.FetchedUtc is { } fetched =>
            $"{Name(kind)} from {WeatherFormat.Clock(fetched, nowUtc, zone)}{Age(nowUtc - fetched)}",
        ForecastState.Incomplete => $"{Name(kind)} incomplete",
        ForecastState.NotLoaded => $"{Name(kind)} not loaded",
        ForecastState.NoForecast => kind == ForecastKind.Current ? "No tidal current data for this place and time" : "No wind forecast for this hour",
        ForecastState.NoneInView => $"Zoom out for the {Name(kind).ToLowerInvariant()}",
        ForecastState.NoProvider => kind == ForecastKind.Current
            ? "Tidal current needs signalk-tidal-currents v0.4.0+"
            : "Wind needs a weather provider plugin",
        ForecastState.NoData => "No tidal current data on the server: open Tidal Currents Manager",
        ForecastState.LoginNeeded => $"{Name(kind)}: log in to the server",
        _ => null,
    };

    // 25 min -> " (25 min old)", 3 h 10 min -> " (3 h old)", 20 s -> "".
    private static string Age(TimeSpan age)
    {
        if (age < TimeSpan.FromMinutes(1)) return "";
        string text = age < TimeSpan.FromHours(1)
            ? $"{((int)age.TotalMinutes).ToString(CultureInfo.InvariantCulture)} min"
            : $"{((int)age.TotalHours).ToString(CultureInfo.InvariantCulture)} h";
        return $" ({text} old)";
    }
}
