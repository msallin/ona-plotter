using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary><see cref="ServerUnitNames"/>: the server's names, and what is
/// shown for one Ona does not know.</summary>
public class ServerUnitNamesTests
{
    private static (UnitSystem Units, List<string> Unknown) Read(params (string Category, string Unit)[] preset)
    {
        var unknown = new List<string>();
        var units = ServerUnitNames.Read(
            category => preset.FirstOrDefault(p => p.Category == category).Unit, unknown);
        return (units, unknown);
    }

    // The presets a signalk-server ships, as its files have them.
    [Test]
    [Arguments(UnitChoice.NauticalMetric, "kn", "m", "m", "naut-mile", "mbar")]
    [Arguments(UnitChoice.NauticalImperialUs, "kn", "foot", "foot", "naut-mile", "inHg")]
    [Arguments(UnitChoice.NauticalImperialUk, "kn", "foot", "foot", "naut-mile", "mbar")]
    [Arguments(UnitChoice.Metric, "km/h", "m", "m", "kilometer", "mbar")]
    [Arguments(UnitChoice.ImperialUs, "mph", "foot", "foot", "mile", "inHg")]
    [Arguments(UnitChoice.ImperialUk, "mph", "foot", "foot", "mile", "mbar")]
    public async Task ShippedPresets_AreTheLocalChoicesOfTheSameName(UnitChoice choice, string speed, string depth,
        string length, string distance, string pressure)
    {
        var (units, unknown) = Read(("speed", speed), ("depth", depth), ("length", length), ("distance", distance),
            ("pressure", pressure));
        await Assert.That(units).IsEqualTo(choice.Units()!);
        await Assert.That(unknown).IsEmpty();
    }

    [Test]
    public async Task OtherUnitsOnaHas()
    {
        var (units, unknown) = Read(("speed", "m/s"), ("depth", "fathom"), ("length", "meter"), ("pressure", "mmHg"));
        await Assert.That(units).IsEqualTo(new UnitSystem(Unit.MetersPerSecond, Unit.Fathoms, Unit.Meters,
            Unit.NauticalMiles, Unit.MillimetersOfMercury));
        await Assert.That(unknown).IsEmpty();
    }

    [Test]
    public async Task AnUnknownUnit_GetsOnasOwn_WithItsOwnSymbol_AndIsNamed()
    {
        // Beaufort has no factor, a hull is not measured in fathoms, and psi
        // is what an older imperial preset asks for.
        var (units, unknown) = Read(("speed", "Bf"), ("depth", "yard"), ("length", "fathom"), ("distance", "m"),
            ("pressure", "psi"));
        await Assert.That(units).IsEqualTo(UnitSystem.NauticalMetric);
        await Assert.That(string.Join(", ", unknown)).IsEqualTo(
            "Bf for speed, yard for depth, fathom for length, m for distance, psi for pressure");
    }

    [Test]
    public async Task ACategoryThePresetLeavesOut_GetsOnasOwn_AndIsNoProblem()
    {
        var (units, unknown) = Read(("depth", "foot"), ("length", ""));
        await Assert.That(units).IsEqualTo(UnitSystem.NauticalMetric with { Depth = Unit.Feet });
        await Assert.That(unknown).IsEmpty();
    }
}
