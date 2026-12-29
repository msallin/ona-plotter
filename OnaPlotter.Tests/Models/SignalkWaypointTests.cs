using OnaPlotter.Models;

namespace OnaPlotter.Tests.Models;

public class SignalkWaypointTests
{
    [Test]
    [Arguments("Harbor", "Harbor")]
    [Arguments(null, "abcdef12")]
    [Arguments("", "abcdef12")]
    [Arguments("  ", "abcdef12")]
    public async Task AWaypoint_IsCalledByItsName_ElseByItsShortId(string? name, string shown) =>
        await Assert.That(new SignalkWaypoint { Id = "abcdef123456", Name = name }.DisplayName).IsEqualTo(shown);
}
