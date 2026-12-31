using OnaPlotter.Models;
using OnaPlotter.Services.Pois;

namespace OnaPlotter.Tests.Services.Pois;

/// <summary>
/// Pin the Overpass QL wire shape per category combination. The
/// builder is pure; we don't need any I/O. The contract this test
/// guards: a tag mapping change has to come through a deliberate
/// edit to a test fixture, not slip in as a "harmless" string tweak.
/// </summary>
public class OverpassQueryBuilderTests
{
    private static IReadOnlySet<MarinePoiCategory> Cat(params MarinePoiCategory[] cats)
        => new HashSet<MarinePoiCategory>(cats);

    [Test]
    public async Task Build_NoCategories_ReturnsNull()
    {
        // Empty set must short-circuit to null so the caller skips the
        // round-trip; otherwise the public Overpass instance gets a
        // useless ping every viewport change with categories off.
        var q = OverpassQueryBuilder.Build(0, 0, 1, 1, Cat());
        await Assert.That(q).IsNull();
    }

    [Test]
    public async Task Build_FuelOnly_RequiresBoatYesFilter()
    {
        // boat=yes is non-negotiable: without it, a fuel query in any
        // coastal-area bbox returns every road petrol station too.
        var q = OverpassQueryBuilder.Build(40, -75, 41, -74, Cat(MarinePoiCategory.Fuel));
        await Assert.That(q).IsNotNull();
        await Assert.That(q!).Contains("\"amenity\"=\"fuel\"");
        await Assert.That(q).Contains("\"boat\"=\"yes\"");
    }

    [Test]
    public async Task Build_BboxOrder_IsSouthWestNorthEast()
    {
        // Overpass takes (S,W,N,E) which is not the app's order (W,S,E,N).
        // The builder takes the app's and re-orders; a regression here would
        // make every query miss the helm's viewport and silently return nothing.
        var q = OverpassQueryBuilder.Build(
            south: 40.10, west: -74.20, north: 41.30, east: -73.40,
            Cat(MarinePoiCategory.Marina));
        await Assert.That(q!).Contains("(40.100000,-74.200000,41.300000,-73.400000)");
    }

    [Test]
    [Arguments(179, 181)]
    [Arguments(-181, -179)]
    public async Task Build_ABoxPast180_IsWrittenAsOverpassTakesIt(double west, double east)
    {
        var q = OverpassQueryBuilder.Build(1, west, 2, east, Cat(MarinePoiCategory.Marina));
        await Assert.That(q!).Contains("(1.000000,179.000000,2.000000,-179.000000)");
    }

    [Test]
    public async Task Build_AllCategories_MentionsEveryDistinctTag()
    {
        // Smoke test: a maximally enabled set must include the
        // primary tag for every category. Adding a new category to
        // the enum without updating the builder would silently send
        // a query that omits it; this assert makes that surface.
        var all = Cat(
            MarinePoiCategory.Fuel,
            MarinePoiCategory.Marina,
            MarinePoiCategory.Harbour,
            MarinePoiCategory.Mooring,
            MarinePoiCategory.Slipway,
            MarinePoiCategory.Pier,
            MarinePoiCategory.Chandlery,
            MarinePoiCategory.DrinkingWater,
            MarinePoiCategory.PumpOut);
        var q = OverpassQueryBuilder.Build(40, -75, 41, -74, all)!;

        await Assert.That(q).Contains("\"amenity\"=\"fuel\"");
        await Assert.That(q).Contains("\"leisure\"=\"marina\"");
        await Assert.That(q).Contains("\"harbour\"=\"yes\"");
        await Assert.That(q).Contains("\"seamark:type\"=\"harbour\"");
        await Assert.That(q).Contains("\"mooring\"=\"yes\"");
        await Assert.That(q).Contains("\"seamark:type\"~\"^mooring\"");
        await Assert.That(q).Contains("\"leisure\"=\"slipway\"");
        await Assert.That(q).Contains("\"man_made\"=\"pier\"");
        await Assert.That(q).Contains("\"shop\"=\"boat\"");
        await Assert.That(q).Contains("\"shop\"=\"ship_chandler\"");
        await Assert.That(q).Contains("\"amenity\"=\"drinking_water\"");
        await Assert.That(q).Contains("\"waste_disposal\"=\"marine\"");
        await Assert.That(q).Contains("\"pumpout\"=\"yes\"");
    }

    [Test]
    public async Task Build_CategoryOrder_IsStable()
    {
        var a = OverpassQueryBuilder.Build(40, -75, 41, -74,
            Cat(MarinePoiCategory.Marina, MarinePoiCategory.Fuel));
        var b = OverpassQueryBuilder.Build(40, -75, 41, -74,
            Cat(MarinePoiCategory.Fuel, MarinePoiCategory.Marina));
        await Assert.That(a).IsEqualTo(b);
    }

    [Test]
    public async Task Build_HeaderEmitsTimeoutAndOutCenter()
    {
        // The "out center tags" suffix is what gives ways/relations
        // a center coord; without it, the parser would drop every
        // non-node element. Pin it so a future tweak doesn't break
        // marina rendering.
        var q = OverpassQueryBuilder.Build(40, -75, 41, -74, Cat(MarinePoiCategory.Marina))!;
        await Assert.That(q).Contains("[out:json][timeout:25]");
        await Assert.That(q).Contains("out center tags;");
    }

    [Test]
    public async Task Build_BboxAtAntimeridian_KeepsLongitudeOrder()
    {
        // Overpass accepts longitudes outside ±180 in the QL bbox
        // form, but the input is clamped to ±180. We don't unwrap; we just
        // serialise what we got. This test pins the negative case so
        // a future "helpful" wrap doesn't regress.
        var q = OverpassQueryBuilder.Build(-1, 179, 1, -179, Cat(MarinePoiCategory.Marina))!;
        await Assert.That(q).Contains("(-1.000000,179.000000,1.000000,-179.000000)");
    }

    // Ways and relations are asked for where such a thing is mapped as one.
    [Test]
    public async Task Build_AsksForTheKindsOfElement_EachTagIsFoundOn()
    {
        const string Box = "(40.000000,-75.000000,41.000000,-74.000000);";

        var q = OverpassQueryBuilder.Build(40, -75, 41, -74, Cat(MarinePoiCategory.Marina, MarinePoiCategory.Mooring));

        await Assert.That(q).IsEqualTo("[out:json][timeout:25][maxsize:16777216];("
            + $"node[\"leisure\"=\"marina\"]{Box}way[\"leisure\"=\"marina\"]{Box}relation[\"leisure\"=\"marina\"]{Box}"
            + $"node[\"mooring\"=\"yes\"]{Box}way[\"mooring\"=\"yes\"]{Box}node[\"seamark:type\"~\"^mooring\"]{Box}"
            + ");out center tags;");
    }
}
