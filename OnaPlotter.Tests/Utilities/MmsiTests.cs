using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Utilities;

public class MmsiTests
{
    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:211234567", "211234567")]
    [Arguments("atons.urn:mrn:imo:mmsi:992111234", "992111234")]
    [Arguments("urn:mrn:imo:mmsi:338246284", "338246284")]
    [Arguments("vessels.urn:mrn:signalk:uuid:c0d79334", null)]
    [Arguments("atons.local-buoy-7", null)]
    [Arguments("vessels.urn:mrn:imo:mmsi:", null)]
    [Arguments("", null)]
    public async Task Of_IsTheNumberAfterTheAnchor_OrNull(string urnOrContext, string? expected) =>
        await Assert.That(Mmsi.Of(urnOrContext)).IsEqualTo(expected);
}
