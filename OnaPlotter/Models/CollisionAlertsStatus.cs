using System.Text.Json;

namespace OnaPlotter.Models;

/// <summary>Sensitivity preset of the Signal K Collision Alerts plugin.</summary>
public enum CollisionAlertsPreset
{
    Harbour,
    Coastal,
    Offshore,
}

public static class CollisionAlertsPresetNames
{
    /// <summary>The plugin's sailing area as its settings page names it.</summary>
    public static string DisplayName(this CollisionAlertsPreset preset) => preset switch
    {
        CollisionAlertsPreset.Harbour => "In harbour",
        CollisionAlertsPreset.Coastal => "Along the coast",
        CollisionAlertsPreset.Offshore => "Offshore",
        _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, null),
    };
}

/// <summary>Why the Signal K Collision Alerts plugin is raising no alarms
/// right now, as its status heartbeat reports it.</summary>
public enum CollisionAlertsQuiet
{
    /// <summary>Not quiet: alarms are raised as usual.</summary>
    None,
    /// <summary>Paused through <c>navigation.collisionAlerts.paused</c>.</summary>
    Paused,
    /// <summary>Own ship is inside one of the plugin's silent regions.</summary>
    Region,
    /// <summary>Own ship is moored and the plugin is set to stay quiet then.</summary>
    Moored,
    /// <summary>Own ship is at anchor and the plugin is set to stay quiet then.</summary>
    Anchored,
    /// <summary>A reason this build does not know; still quiet.</summary>
    Other,
}

/// <summary>
/// The plugin's status heartbeat on
/// <c>navigation.collisionAlerts.status</c>, as last received. Plugin
/// versions without the heartbeat never publish it, so consumers treat a
/// null status as "unknown", never as "not evaluating".
/// <para>Wire example:</para>
/// <code>
/// { "evaluating": true, "preset": "coastal", "quiet": null }
///   -> (true, Coastal, None)
/// { "evaluating": true, "preset": "harbour", "quiet": "region" }
///   -> (true, Harbour, Region)
/// </code>
/// </summary>
/// <param name="Evaluating">Whether the plugin is running its evaluation
/// loop.</param>
/// <param name="Preset">Active sensitivity preset; null when absent or
/// unknown to this build.</param>
/// <param name="Quiet">Why no alarms are raised; <see cref="CollisionAlertsQuiet.None"/>
/// when the wire value is null or absent.</param>
/// <param name="ReceivedUtc">Client-clock instant the heartbeat was sent:
/// the delta's own timestamp mapped onto the client clock, so a cached
/// value the server replays on resubscribe keeps its real age; MinValue when
/// nothing tells it. Drives the freshness check.</param>
public sealed record CollisionAlertsStatus(
    bool Evaluating,
    CollisionAlertsPreset? Preset,
    CollisionAlertsQuiet Quiet,
    DateTime ReceivedUtc)
{
    /// <summary>Parses the heartbeat object. A value without a boolean
    /// <c>evaluating</c> (not an object, field missing or mistyped) parses
    /// as a plugin that is not evaluating, so a malformed heartbeat hands
    /// every target back to the local CPA rule rather than reading as a
    /// live plugin.</summary>
    public static CollisionAlertsStatus Parse(JsonElement value, DateTime receivedUtc)
    {
        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("evaluating", out var evalEl)
            || evalEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return NotEvaluating(receivedUtc);

        CollisionAlertsPreset? preset = null;
        if (value.TryGetProperty("preset", out var presetEl) && presetEl.ValueKind == JsonValueKind.String)
        {
            preset = presetEl.GetString() switch
            {
                "harbour" => CollisionAlertsPreset.Harbour,
                "coastal" => CollisionAlertsPreset.Coastal,
                "offshore" => CollisionAlertsPreset.Offshore,
                _ => null,
            };
        }

        var quiet = CollisionAlertsQuiet.None;
        if (value.TryGetProperty("quiet", out var quietEl) && quietEl.ValueKind == JsonValueKind.String)
        {
            quiet = quietEl.GetString() switch
            {
                "paused" => CollisionAlertsQuiet.Paused,
                "region" => CollisionAlertsQuiet.Region,
                "moored" => CollisionAlertsQuiet.Moored,
                "anchored" => CollisionAlertsQuiet.Anchored,
                _ => CollisionAlertsQuiet.Other,
            };
        }

        return new CollisionAlertsStatus(evalEl.GetBoolean(), preset, quiet, receivedUtc);
    }

    /// <summary>A heartbeat that could not be read.</summary>
    public static CollisionAlertsStatus NotEvaluating(DateTime receivedUtc)
        => new(false, null, CollisionAlertsQuiet.None, receivedUtc);
}
