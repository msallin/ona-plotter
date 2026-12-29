using OnaPlotter.Models;

namespace OnaPlotter.Tests.Models;

public class SignalkRouteTests
{
    [Test]
    [Arguments("own", "properties", "own")]
    [Arguments(null, "properties", "properties")]
    [Arguments(" ", "properties", "properties")]
    [Arguments(null, null, null)]
    public async Task The_Routes_Own_Description_Counts_Before_The_Properties_One(string? own, string? properties, string? counts)
    {
        var route = new SignalkRoute
        {
            Description = own,
            Feature = new GeoJsonFeature { Properties = new GeoJsonProperties { Description = properties } },
        };

        await Assert.That(route.EffectiveDescription).IsEqualTo(counts);
    }
}
