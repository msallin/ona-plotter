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

    /// <summary>What is wrong with the wind on the chart; null when nothing
    /// is.</summary>
    public static string? Wind(ForecastStatus status, DateTime nowUtc, TimeZoneInfo zone) => status.State switch
    {
        ForecastState.Stale when status.FetchedUtc is { } fetched =>
            $"Wind forecast from {WeatherFormat.Clock(fetched, nowUtc, zone)}{Age(nowUtc - fetched)}",
        ForecastState.Incomplete => "Wind forecast incomplete",
        ForecastState.NotLoaded => "Wind forecast not loaded",
        ForecastState.NoForecast => "No wind forecast for this hour",
        ForecastState.NoProvider => "Wind needs a weather provider plugin",
        ForecastState.LoginNeeded => "Wind forecast: log in to the server",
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
