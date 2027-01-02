using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>One line on an alarm's Settings card.</summary>
/// <param name="Text">What the helm reads.</param>
/// <param name="Blocked">The alarm is switched on but can't sound; false
/// for plain information.</param>
public readonly record struct AlarmReadinessLine(string Text, bool Blocked);

/// <summary>
/// Tells the helm when an alarm that is switched on can't sound right now
/// (a missing sensor, a timeout of 0), which its switch alone would hide.
/// Display only: the rules decide for themselves. Each case mirrors the
/// early returns of its rule, so a new prerequisite in a rule belongs here
/// too.
/// </summary>
public static class AlarmReadiness
{
    /// <summary>The line for <paramref name="rule"/>, or null when there is
    /// nothing to say: the rule is switched off, can sound, or has no
    /// prerequisite worth a line.</summary>
    /// <param name="waitingToRearm">The helm dismissed the alarm and the rule
    /// stays quiet until the danger has cleared for a while or grown
    /// (<see cref="IAlarmRule.IsWaitingToRearm"/>).</param>
    public static AlarmReadinessLine? For(AlarmRuleId rule, IAppSettings settings, NavigationData data,
        WeatherForecastStore weather, DateTime nowUtc, UnitSystem units, bool waitingToRearm = false)
    {
        if (rule.IsDisabledIn(settings.DisabledAlarmRules)) return null;
        return rule switch
        {
            AlarmRuleId.Shallow => Shallow(settings, data, waitingToRearm, units.Depth),
            AlarmRuleId.DepthLost => DepthLost(settings, data),
            AlarmRuleId.PositionLost => data.Position is null
                ? Blocked("Not working: no GPS position received yet.") : null,
            AlarmRuleId.Hazard => data.Position is null || data.IsPositionFixLost
                ? Blocked("Not working: no GPS position.") : null,
            AlarmRuleId.WindShift => data.WindDirectionTrue is null
                ? Blocked("Not working: no true wind direction.") : null,
            AlarmRuleId.AnchorDrag => AnchorDrag(data),
            AlarmRuleId.Cpa => Cpa(settings, data),
            AlarmRuleId.Deadman => Deadman(settings),
            AlarmRuleId.AnchorTide => AnchorTide(settings, data, nowUtc),
            AlarmRuleId.Weather => Weather(weather),
            AlarmRuleId.Approach or AlarmRuleId.Sart or AlarmRuleId.CollisionAlerts or AlarmRuleId.ServerNotification
                or AlarmRuleId.OtherServerCpa or AlarmRuleId.AnchorIncomplete => null,
        };
    }

    private static AlarmReadinessLine? Shallow(IAppSettings settings, NavigationData data, bool waitingToRearm, Unit unit)
    {
        if (settings.DepthAlarmThreshold <= 0) return Blocked("Off: the depth is set to 0.");
        if (data.GroundingDepth is not { } depth) return Blocked("Not working: no depth data.");
        if (waitingToRearm)
            return Blocked($"Dismissed: stays quiet until the depth has been clear for {ShallowAlarmRule.RearmClearDuration.TotalMinutes:0} min, or falls below half.");
        string from = depth.From switch
        {
            DepthReference.Keel => "below the keel",
            DepthReference.Transducer => "below the depth sensor, not the keel",
            DepthReference.Surface => "from the water surface, not the keel",
        };
        return new($"Measured {from}: now {unit.Text(depth.Meters)} {unit.Symbol}.", Blocked: false);
    }

    private static AlarmReadinessLine? DepthLost(IAppSettings settings, NavigationData data)
    {
        if (settings.DepthAlarmThreshold <= 0 || AlarmRuleId.Shallow.IsDisabledIn(settings.DisabledAlarmRules))
            return Blocked("Off: SHALLOW is off.");
        // Lost is what this alarm reports; never published is what it can't.
        return data.GroundingDepth is null && !data.IsDepthLost
            ? Blocked("Not working: no depth received yet.")
            : null;
    }

    private static AlarmReadinessLine? AnchorDrag(NavigationData data)
    {
        if (!data.AnchorActive) return null;
        if (data.AnchorMaxRadius is null) return Blocked("Not working: no circle set for this anchor.");
        if (data.AnchorDistanceLastKnown is null) return Blocked("Not working: the distance to the anchor is missing.");
        return data.IsAnchorPluginSilent
            ? new("The anchor plugin is silent: the server's anchor alarm may not work. This plotter measures by its own GPS position.", Blocked: false)
            : null;
    }

    private static AlarmReadinessLine? Cpa(IAppSettings settings, NavigationData data)
    {
        if (settings.HarborMode) return Blocked("Paused: Harbour mode is on.");
        return data.IsFixOrMotionLost || CpaOwnState.From(data, settings.CpaZoneSet) is null
            ? Blocked("This plotter can't judge other boats: no GPS position, speed or course.")
            : null;
    }

    private static AlarmReadinessLine? Deadman(IAppSettings settings)
    {
        if (settings.DeadmanTimeoutMinutes > 0) return null;
        if (DeadmanAlarmRule.ActiveTimeoutMinutes(settings) > 0)
            return new("On now. Off when Night mode is off: the day timeout is 0.", Blocked: false);
        return settings.DeadmanNightMinutes > 0
            ? Blocked("Off unless Night mode is on: the day timeout is 0.")
            : Blocked("Off: both timeouts are 0.");
    }

    private static AlarmReadinessLine? AnchorTide(IAppSettings settings, NavigationData data, DateTime nowUtc)
    {
        var missing = new List<string>(3);
        if (AnchorTideAlarmRule.MissingInput(data, nowUtc) is AnchorTideInput.TideHeight or AnchorTideInput.LowWater)
            missing.Add("no tide data");
        // Depth below the keel is enough by itself; a sensor depth also
        // needs the draft. The rule rides through a sounder's short gap.
        if (data.DepthBelowKeelLastKnown is null)
        {
            if (data.DepthLastKnown is null) missing.Add("no depth");
            else if (data.DraftFromSignalK is not > 0) missing.Add("no boat draught");
        }
        if (missing.Count > 0) return Blocked($"Not working: {string.Join(", ", missing)}.");
        return TidePrediction.LowWatersAhead(data.TideHeightLow, data.TideTimeLow, data.TideForecast,
                nowUtc, settings.AnchorTideHorizonHours).Count == 0
            ? new($"No low tide within the look-ahead of {settings.AnchorTideHorizonHours.ToString("0", CultureInfo.InvariantCulture)} h.", Blocked: false)
            : null;
    }

    private static AlarmReadinessLine? Weather(WeatherForecastStore weather) => weather.Availability switch
    {
        WeatherAvailability.NoWeatherApi or WeatherAvailability.NoProvider =>
            Blocked("Not working: no weather source on the server."),
        WeatherAvailability.Unknown or WeatherAvailability.Available =>
            weather.WarningsSupported == false ? Blocked("Not working: your weather source sends no warnings.")
            : weather.LastFailure == WeatherFailure.Auth ? Blocked("Not working: the server wants you to sign in.")
            : null,
    };

    private static AlarmReadinessLine Blocked(string text) => new(text, Blocked: true);
}
