using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class NavigationStatesTests
{
    [Test]
    // The Signal K schema.
    [Arguments("not under command", NavigationStateClass.Restricted)]
    [Arguments("anchored", NavigationStateClass.AtRest)]
    [Arguments("moored", NavigationStateClass.AtRest)]
    [Arguments("sailing", NavigationStateClass.Sailing)]
    [Arguments("motoring", NavigationStateClass.UnderWay)]
    [Arguments("towing < 200m", NavigationStateClass.UnderWay)]
    [Arguments("towing > 200m", NavigationStateClass.UnderWay)]
    [Arguments("pushing", NavigationStateClass.UnderWay)]
    [Arguments("fishing", NavigationStateClass.Fishing)]
    [Arguments("fishing-hampered", NavigationStateClass.Fishing)]
    [Arguments("trawling", NavigationStateClass.Fishing)]
    [Arguments("trawling-shooting", NavigationStateClass.Fishing)]
    [Arguments("trawling-hauling", NavigationStateClass.Fishing)]
    [Arguments("pilotage", NavigationStateClass.UnderWay)]
    [Arguments("not-under-way", NavigationStateClass.Unknown)]
    [Arguments("aground", NavigationStateClass.Aground)]
    [Arguments("restricted manouverability", NavigationStateClass.Restricted)]
    [Arguments("restricted manouverability towing < 200m", NavigationStateClass.Restricted)]
    [Arguments("restricted manouverability towing > 200m", NavigationStateClass.Restricted)]
    [Arguments("restricted manouverability underwater operations", NavigationStateClass.Restricted)]
    [Arguments("constrained by draft", NavigationStateClass.ConstrainedByDraft)]
    [Arguments("mine clearance", NavigationStateClass.Restricted)]
    [Arguments("reserved for future use-11", NavigationStateClass.Unknown)]
    // Sent for AIS besides.
    [Arguments("hazardous material high speed", NavigationStateClass.UnderWay)]
    [Arguments("hazardous material wing in ground", NavigationStateClass.UnderWay)]
    [Arguments("ais-sart", NavigationStateClass.Unknown)]
    [Arguments("default", NavigationStateClass.Unknown)]
    // Plain words of plugins.
    [Arguments("drifting", NavigationStateClass.UnderWay)]
    [Arguments("under way", NavigationStateClass.UnderWay)]
    [Arguments("under way using engine", NavigationStateClass.UnderWay)]
    [Arguments("under way sailing", NavigationStateClass.Sailing)]
    [Arguments("engaged in fishing", NavigationStateClass.Fishing)]
    // Other spellings.
    [Arguments("restricted manoeuverability", NavigationStateClass.Restricted)]
    [Arguments("restricted maneuverability", NavigationStateClass.Restricted)]
    [Arguments("restricted manoeuvrability", NavigationStateClass.Restricted)]
    [Arguments("restricted manoeuvrability underwater operations", NavigationStateClass.Restricted)]
    [Arguments("constrained by her draught", NavigationStateClass.ConstrainedByDraft)]
    [Arguments("power-driven vessel towing astern", NavigationStateClass.UnderWay)]
    [Arguments("power-driven vessel towing alongside", NavigationStateClass.UnderWay)]
    [Arguments(null, NavigationStateClass.Unknown)]
    public async Task EveryStateHasItsClass(string? state, NavigationStateClass expected)
        => await Assert.That(NavigationStates.ClassOf(state)).IsEqualTo(expected);
}
