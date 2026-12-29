using OnaPlotter.Services;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests;

public class AtonTypeCatalogTests
{
    // Every code of ITU-R M.1371-5 table 74, in its order: 0 to 4 in general,
    // 5 to 19 fixed, 20 to 31 floating.
    [Test]
    [Arguments(0, AtonSymbol.Unknown, AtonSide.None)] // not specified
    [Arguments(1, AtonSymbol.Unknown, AtonSide.None)] // reference point
    [Arguments(2, AtonSymbol.Unknown, AtonSide.None)] // RACON
    [Arguments(3, AtonSymbol.Unknown, AtonSide.None)] // fixed structure off shore
    [Arguments(4, AtonSymbol.Unknown, AtonSide.None)] // emergency wreck marking buoy
    [Arguments(5, AtonSymbol.Unknown, AtonSide.None)] // light without sectors
    [Arguments(6, AtonSymbol.Unknown, AtonSide.None)] // light with sectors
    [Arguments(7, AtonSymbol.Unknown, AtonSide.None)] // leading light front
    [Arguments(8, AtonSymbol.Unknown, AtonSide.None)] // leading light rear
    [Arguments(9, AtonSymbol.Cardinal, AtonSide.North)]
    [Arguments(10, AtonSymbol.Cardinal, AtonSide.East)]
    [Arguments(11, AtonSymbol.Cardinal, AtonSide.South)]
    [Arguments(12, AtonSymbol.Cardinal, AtonSide.West)]
    [Arguments(13, AtonSymbol.Lateral, AtonSide.Port)]
    [Arguments(14, AtonSymbol.Lateral, AtonSide.Starboard)]
    [Arguments(15, AtonSymbol.Lateral, AtonSide.Port)] // preferred channel port hand
    [Arguments(16, AtonSymbol.Lateral, AtonSide.Starboard)] // preferred channel starboard hand
    [Arguments(17, AtonSymbol.IsolatedDanger, AtonSide.None)]
    [Arguments(18, AtonSymbol.SafeWater, AtonSide.None)]
    [Arguments(19, AtonSymbol.Special, AtonSide.None)]
    [Arguments(20, AtonSymbol.Cardinal, AtonSide.North)]
    [Arguments(21, AtonSymbol.Cardinal, AtonSide.East)]
    [Arguments(22, AtonSymbol.Cardinal, AtonSide.South)]
    [Arguments(23, AtonSymbol.Cardinal, AtonSide.West)]
    [Arguments(24, AtonSymbol.Lateral, AtonSide.Port)]
    [Arguments(25, AtonSymbol.Lateral, AtonSide.Starboard)]
    [Arguments(26, AtonSymbol.Lateral, AtonSide.Port)] // preferred channel port hand
    [Arguments(27, AtonSymbol.Lateral, AtonSide.Starboard)] // preferred channel starboard hand
    [Arguments(28, AtonSymbol.IsolatedDanger, AtonSide.None)]
    [Arguments(29, AtonSymbol.SafeWater, AtonSide.None)]
    [Arguments(30, AtonSymbol.Special, AtonSide.None)]
    [Arguments(31, AtonSymbol.Unknown, AtonSide.None)] // light vessel, LANBY, rig
    // Not of the table.
    [Arguments(-1, AtonSymbol.BaseStation, AtonSide.None)]
    [Arguments(32, AtonSymbol.Unknown, AtonSide.None)]
    [Arguments(null, AtonSymbol.Unknown, AtonSide.None)]
    public async Task EveryTypeCode_HasTheSymbolOfItsMark(int? typeId, AtonSymbol symbol, AtonSide side)
    {
        await Assert.That(Lookup(typeId)).IsEqualTo(new AtonTypeInfo(symbol, side));
    }
}
