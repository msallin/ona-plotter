using System.Collections.Frozen;

namespace OnaPlotter.Services;

/// <summary>What a vessel's reported <c>navigation.state</c> means for
/// collision avoidance.</summary>
public enum NavigationStateClass
{
    /// <summary>Not reported, or a value that says nothing about the
    /// vessel's motion or duties.</summary>
    Unknown,
    /// <summary>Moored or at anchor.</summary>
    AtRest,
    /// <summary>Aground: at rest, and a hazard to keep clear of.</summary>
    Aground,
    /// <summary>Not under command, or restricted in her ability to
    /// manoeuvre: she cannot keep out of the way, whatever her speed.</summary>
    Restricted,
    /// <summary>Fishing or trawling, with gear that restricts her.</summary>
    Fishing,
    /// <summary>Constrained by her draught.</summary>
    ConstrainedByDraft,
    /// <summary>Under way under sail.</summary>
    Sailing,
    /// <summary>Any other state of a vessel under way.</summary>
    UnderWay,
}

/// <summary>The one table of <c>navigation.state</c> values: those of the
/// Signal K schema, what the NMEA 0183 and NMEA 2000 parsers send for AIS, and
/// a few plain words and other spellings that plugins may publish.</summary>
public static class NavigationStates
{
    // Signal K's own spelling first. The schema has forms with a suffix, such as
    // "restricted manouverability underwater operations".
    private static readonly string[] RestrictedPrefixes =
    [
        "restricted manouverability",
        "restricted manoeuverability",
        "restricted maneuverability",
        "restricted manoeuvrability",
    ];

    private static readonly FrozenDictionary<string, NavigationStateClass> Classes =
        new Dictionary<string, NavigationStateClass>
        {
            ["moored"] = NavigationStateClass.AtRest,
            ["anchored"] = NavigationStateClass.AtRest,
            ["aground"] = NavigationStateClass.Aground,
            ["not under command"] = NavigationStateClass.Restricted,
            ["mine clearance"] = NavigationStateClass.Restricted,
            ["fishing"] = NavigationStateClass.Fishing,
            ["fishing-hampered"] = NavigationStateClass.Fishing,
            ["trawling"] = NavigationStateClass.Fishing,
            ["trawling-shooting"] = NavigationStateClass.Fishing,
            ["trawling-hauling"] = NavigationStateClass.Fishing,
            ["engaged in fishing"] = NavigationStateClass.Fishing,
            ["constrained by draft"] = NavigationStateClass.ConstrainedByDraft,
            ["constrained by her draught"] = NavigationStateClass.ConstrainedByDraft,
            ["motoring"] = NavigationStateClass.UnderWay,
            ["sailing"] = NavigationStateClass.Sailing,
            ["pushing"] = NavigationStateClass.UnderWay,
            ["pilotage"] = NavigationStateClass.UnderWay,
            ["towing < 200m"] = NavigationStateClass.UnderWay,
            ["towing > 200m"] = NavigationStateClass.UnderWay,
            ["power-driven vessel towing astern"] = NavigationStateClass.UnderWay,
            ["power-driven vessel towing alongside"] = NavigationStateClass.UnderWay,
            ["hazardous material high speed"] = NavigationStateClass.UnderWay,
            ["hazardous material wing in ground"] = NavigationStateClass.UnderWay,
            ["drifting"] = NavigationStateClass.UnderWay,
            ["under way"] = NavigationStateClass.UnderWay,
            ["under way using engine"] = NavigationStateClass.UnderWay,
            ["under way sailing"] = NavigationStateClass.Sailing,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The class of a state in lower case, as
    /// <see cref="Models.AisVessel.NavigationState"/> holds it.</summary>
    public static NavigationStateClass ClassOf(string? state)
    {
        if (state is null) return NavigationStateClass.Unknown;
        if (Classes.TryGetValue(state, out var known)) return known;
        foreach (string prefix in RestrictedPrefixes)
        {
            if (state.StartsWith(prefix, StringComparison.Ordinal)) return NavigationStateClass.Restricted;
        }
        return NavigationStateClass.Unknown;
    }
}
