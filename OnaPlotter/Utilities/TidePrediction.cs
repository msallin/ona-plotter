using System.Globalization;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>A predicted low water in the look-ahead window.</summary>
public readonly record struct LowWater(double Level, DateTime TimeUtc);

/// <summary>How far ahead the lows are known, for the Settings status.</summary>
public enum TideCoverage
{
    /// <summary>No tides resource: only the published next low.</summary>
    NextLowNoForecast,
    /// <summary>A tides resource that fails <see cref="TidePrediction.ForecastUsable"/>
    /// (another datum or station, or a stalled plugin): only the next low.</summary>
    NextLowForecastRejected,
    /// <summary>The forecast's lows over the whole look-ahead.</summary>
    LookAhead,
}

/// <summary>A distance as it is shown: the rounded number in the helm's unit
/// and how many decimals it has ("10.0" just under ten is not "10").</summary>
public readonly record struct RoundedDistance(double Value, int Decimals);

/// <summary>
/// Tide-prediction rules shared by the ANCHOR TIDE alarm, the Auto anchor
/// radius and the tide displays: which low water to plan for, and when a
/// prediction comes from a station too far away to trust closely.
/// </summary>
public static class TidePrediction
{
    /// <summary>Default look-ahead for the lowest low water: one night at
    /// anchor spans two lows of unequal height in semidiurnal waters.</summary>
    public const double DefaultHorizonHours = 24.0;

    /// <summary>Beyond this distance (metres) a station's prediction is
    /// flagged as less reliable. Tide range and timing can change within
    /// a few tens of km along a coast or across a bank; signalk-tides
    /// itself only stops using a station past 100 km.</summary>
    public const double FarStationMeters = 30_000;

    // A forecast low matches the plugin's next low when both describe the
    // same event. The tolerances absorb re-sampling of the same harmonic
    // prediction (the resource is recomputed per request) while still
    // telling a different station or datum apart, whose levels typically
    // differ by decimetres to metres.
    internal static readonly TimeSpan MatchTimeTolerance = TimeSpan.FromMinutes(15);
    internal const double MatchLevelToleranceMeters = 0.1;
    // Keeps the inclusive 0.1 m limit inclusive in floating point
    // (0.4 - 0.3 = 0.10000000000000003).
    private const double LevelEpsilon = 1e-9;

    /// <summary>How long a published low may lie in the past and still
    /// vouch for the forecast. The grace covers the hand-over from a
    /// passed low to the next one (plus the 10 s subscription period) so
    /// an alarm about a later low doesn't drop out and re-sound at every
    /// low water; longer means the plugin stopped updating.
    /// <para>Assumes the tide plugin republishes <c>timeLow</c>, moved on
    /// to the next upcoming low, at least about once a minute. True for
    /// signalk-tides (recomputes every 60 s) and for every
    /// signalk-tides-api provider that serves the <c>tides</c> resource:
    /// they republish their cached extremes every minute, taking the
    /// first low strictly after now. Providers without the resource
    /// (worldtides.info, measured-level-only ones) never reach this
    /// check. A plugin publishing less often needs a longer grace.</para></summary>
    internal static readonly TimeSpan PublishedLowGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The predicted lows after <paramref name="nowUtc"/> and no later
    /// than <paramref name="horizonHours"/> ahead, in time order; empty
    /// when none is known in that window.
    /// <para>The forecast is used only when it contains the low the
    /// plugin publishes as <paramref name="heightLow"/> /
    /// <paramref name="timeLow"/>. That match is the datum check: callers
    /// subtract these levels from <c>environment.tide.heightNow</c>, and
    /// a forecast from another provider, station or datum (e.g. NAP
    /// against chart datum) would turn that difference into a fake drop
    /// of a metre or more. Without a match the plugin's own next low is
    /// the only one, which is in the same datum as heightNow. The
    /// published low is always kept as published, so a forecast can add
    /// lows but never soften the next one.</para>
    /// </summary>
    public static IReadOnlyList<LowWater> LowWatersAhead(
        double? heightLow, DateTime? timeLow, TideForecast? forecast,
        DateTime nowUtc, double horizonHours)
    {
        if (heightLow is not double busLevel || !double.IsFinite(busLevel)) return [];
        if (timeLow is not DateTime busTime) return [];
        if (!double.IsFinite(horizonHours) || horizonHours <= 0) horizonHours = DefaultHorizonHours;
        DateTime end = nowUtc.AddHours(horizonHours);

        var lows = new List<LowWater>();
        if (busTime > nowUtc && busTime <= end)
            lows.Add(new LowWater(busLevel, busTime));

        if (forecast is not null && ForecastUsable(busLevel, busTime, forecast, nowUtc))
        {
            foreach (var e in forecast.Extremes)
            {
                // The published low stands for its forecast copy, which
                // may sit up to the tolerances higher or later.
                if (!e.IsLow || e.TimeUtc <= nowUtc || e.TimeUtc > end || Matches(e, busLevel, busTime)) continue;
                lows.Add(new LowWater(e.Level, e.TimeUtc));
            }
            lows.Sort(static (a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
        }
        return lows;
    }

    /// <summary>
    /// Whether <see cref="LowWatersAhead"/> takes the forecast's lows: it
    /// must contain the published next low (the datum check), and that
    /// low must not have passed beyond <see cref="PublishedLowGrace"/>
    /// (a passed low means the plugin stopped updating, so heightNow is
    /// frozen too and no later low can be judged against it).
    /// </summary>
    public static bool ForecastUsable(double? heightLow, DateTime? timeLow, TideForecast? forecast, DateTime nowUtc) =>
        forecast is not null
        && heightLow is double level && double.IsFinite(level)
        && timeLow is DateTime time
        && time > nowUtc - PublishedLowGrace
        && ContainsLow(forecast, level, time);

    /// <summary>Which lows <see cref="LowWatersAhead"/> can see right now.</summary>
    public static TideCoverage Coverage(double? heightLow, DateTime? timeLow, TideForecast? forecast, DateTime nowUtc) =>
        forecast is null ? TideCoverage.NextLowNoForecast
        : ForecastUsable(heightLow, timeLow, forecast, nowUtc) ? TideCoverage.LookAhead
        : TideCoverage.NextLowForecastRejected;

    /// <summary>The lowest of <see cref="LowWatersAhead"/> (ties go to the
    /// earliest), or null when the window holds no low.</summary>
    public static LowWater? LowestLowWater(
        double? heightLow, DateTime? timeLow, TideForecast? forecast,
        DateTime nowUtc, double horizonHours)
    {
        LowWater? lowest = null;
        foreach (var low in LowWatersAhead(heightLow, timeLow, forecast, nowUtc, horizonHours))
        {
            if (lowest is null || low.Level < lowest.Value.Level) lowest = low;
        }
        return lowest;
    }

    /// <summary>True when the forecast holds a low at the same time and
    /// height as the plugin's published next low.</summary>
    internal static bool ContainsLow(TideForecast forecast, double level, DateTime timeUtc)
    {
        foreach (var e in forecast.Extremes)
        {
            if (Matches(e, level, timeUtc)) return true;
        }
        return false;
    }

    private static bool Matches(TideExtreme e, double level, DateTime timeUtc) =>
        e.IsLow
        && (e.TimeUtc - timeUtc).Duration() <= MatchTimeTolerance
        && Math.Abs(e.Level - level) <= MatchLevelToleranceMeters + LevelEpsilon;

    /// <summary>True when <c>environment.tide.stationDistance</c> is
    /// published and beyond <see cref="FarStationMeters"/>. An absent
    /// distance (another plugin, or a station picked by hand) is not
    /// flagged.</summary>
    public static bool IsStationFar(double? distanceMeters) =>
        distanceMeters is double d && d > FarStationMeters;

    /// <summary>Station distance for display (<see cref="UnitSystem.Ashore"/>):
    /// "4.2 km" below 10 km, "42 km" above; null when not published.</summary>
    public static string? FormatDistance(double? distanceMeters, UnitSystem units) =>
        RoundDistance(distanceMeters, units) is { } shown
            ? $"{shown.Value.ToString(shown.Decimals == 0 ? "F0" : "F1", CultureInfo.InvariantCulture)} {units.Ashore.Symbol}"
            : null;

    /// <summary>The number <see cref="FormatDistance"/> prints, for a change
    /// check that needs no text; null when it prints nothing.</summary>
    public static RoundedDistance? RoundDistance(double? distanceMeters, UnitSystem units)
    {
        if (distanceMeters is not double d || !double.IsFinite(d) || d < 0) return null;
        double value = units.Ashore.FromSi(d);
        int decimals = value < 10 ? 1 : 0;
        return new(Math.Round(value, decimals), decimals);
    }

    /// <summary>Station name with its distance when both are known, e.g.
    /// "Eleuthera Island, east coast · 42 km"; just the name, or just the
    /// distance, when only one is.</summary>
    public static string? StationLabel(string? stationName, double? distanceMeters, UnitSystem units)
    {
        string? name = string.IsNullOrWhiteSpace(stationName) ? null : stationName;
        string? dist = FormatDistance(distanceMeters, units);
        if (name is null) return dist;
        return dist is null ? name : $"{name} · {dist}";
    }
}
