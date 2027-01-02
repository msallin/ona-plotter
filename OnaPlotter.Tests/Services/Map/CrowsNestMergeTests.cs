using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>With names and positions of both sources' answers for Newport and
/// the Solent.</summary>
public class CrowsNestMergeTests
{
    private static readonly Dictionary<string, string> NoTags = [];

    private static CrowsNestPoint Point(string id, string? name, double lat, double lon,
        CrowsNestType type = CrowsNestType.Marina) => FakeCrowsNestNotesApi.Point(id, type, lat, lon, name);

    private static MarinePoiPayload Osm(string id, string? name, double lat, double lon,
        MarinePoiCategory category = MarinePoiCategory.Marina) => new(id, category, lat, lon, name, NoTags);

    private static readonly CrowsNestPoint PortSolent =
        Point("activecaptain-18381", "Port Solent Marina", 50.843610, -1.102613);
    private static readonly MarinePoiPayload PortSolentOsm = Osm("r65337", "Port Solent", 50.842952, -1.099189);

    [Test]
    [Arguments(MarinePoiCategory.Marina)]
    [Arguments(MarinePoiCategory.Fuel)]
    public async Task The_Same_Osm_Object_Is_Drawn_As_The_Osm_Poi(MarinePoiCategory drawnAs)
    {
        var osm = Osm("w498576516", "Gosport Marina", 50.798302, -1.119162, drawnAs);

        var (kept, marks) = CrowsNestMerge.Merge([osm],
            [Point("openseamap-way_498576516", "Gosport Marina", 50.798302, -1.119162)]);

        await Assert.That(kept).IsEquivalentTo([osm]);
        await Assert.That(marks).IsEmpty();
    }

    [Test]
    public async Task The_Same_Osm_Object_Beside_Another_Sources_Point_Is_One_Mark()
    {
        var (kept, marks) = CrowsNestMerge.Merge([PortSolentOsm],
            [Point("openseamap-relation_65337", "Port Solent", 50.842952, -1.099189), PortSolent]);

        await Assert.That(kept).IsEmpty();
        await Assert.That(marks).IsEquivalentTo([new CrowsNestMark(PortSolent, PortSolentOsm)]);
    }

    [Test]
    public async Task A_Hazard_Takes_No_Part()
    {
        var marina = Osm("w1", "Gosport Marina", 50.798302, -1.119162);

        var (kept, marks) = CrowsNestMerge.Merge([marina],
        [
            Point("openseamap-way_1", "Gosport Marina", 50.798302, -1.119162, CrowsNestType.Hazard),
            Point("activecaptain-2", null, 50.798302, -1.119162, CrowsNestType.Hazard),
        ]);

        await Assert.That(kept).IsEquivalentTo([marina]);
        await Assert.That(marks.Select(m => m.Twin)).IsEquivalentTo([(MarinePoiPayload?)null, null]);
    }

    [Test]
    public async Task The_Same_Name_Across_A_Large_Basin_Is_One_Mark_With_The_Poi_As_Its_Twin()
    {
        var (kept, marks) = CrowsNestMerge.Merge([PortSolentOsm], [PortSolent]);

        await Assert.That(kept).IsEmpty();
        await Assert.That(marks).IsEquivalentTo([new CrowsNestMark(PortSolent, PortSolentOsm)]);
    }

    [Test]
    // The same name, 600 m apart.
    [Arguments("Gosport Marina", "Gosport Marina", 50.803929, false)]
    // Two names, 18 m apart: never one.
    [Arguments("Gosport Marina", "Gosport Boat Yard", 50.798700, false)]
    [Arguments("Ryde Harbour Isle of Wight", "Ryde Harbour", 50.798700, false)]
    // One unnamed, 16 m and 58 m apart.
    [Arguments(null, "Gosport Marina", 50.798678, true)]
    [Arguments(null, "Gosport Marina", 50.799056, false)]
    // A name with nothing left is none.
    [Arguments("Marina", "Gosport Marina", 50.798678, true)]
    // Apostrophes, case and punctuation do not count.
    [Arguments("ST. MARY'S marina", "St Marys", 50.799056, true)]
    public async Task Same_Place_From_Other_Data(string? name, string? osmName, double lat, bool one)
    {
        var (kept, marks) = CrowsNestMerge.Merge([Osm("n1", osmName, 50.798534, -1.119162)],
            [Point("activecaptain-1", name, lat, -1.119162)]);

        await Assert.That(kept.Length).IsEqualTo(one ? 0 : 1);
        await Assert.That(marks.Single().Twin is not null).IsEqualTo(one);
    }

    [Test]
    public async Task Of_Two_Ramps_By_One_Slipway_The_Nearest_Is_Paired()
    {
        var slip = Osm("w7", null, 41.48, -71.32, MarinePoiCategory.Slipway);
        var far = Point("activecaptain-1", "Elm Street Boat Ramp", 41.48014, -71.32, CrowsNestType.BoatRamp);
        var near = Point("activecaptain-2", "Elm Street Boat Ramp", 41.48002, -71.32, CrowsNestType.BoatRamp);

        var (kept, marks) = CrowsNestMerge.Merge([slip], [far, near]);

        await Assert.That(kept).IsEmpty();
        await Assert.That(marks).IsEquivalentTo([new CrowsNestMark(far, null), new CrowsNestMark(near, slip)]);
    }

    [Test]
    public async Task A_Marina_Is_Not_A_Slipway_And_An_Empty_Side_Is_Passed_On()
    {
        var slip = Osm("w7", null, 50.843610, -1.102613, MarinePoiCategory.Slipway);
        MarinePoiPayload[] osm = [slip];

        await Assert.That(CrowsNestMerge.Merge(osm, [PortSolent]).Osm).IsSameReferenceAs(osm);
        await Assert.That(CrowsNestMerge.Merge(osm, []).Osm).IsSameReferenceAs(osm);
        await Assert.That(CrowsNestMerge.Merge([], [PortSolent]).CrowsNest)
            .IsEquivalentTo([new CrowsNestMark(PortSolent, null)]);
    }
}
