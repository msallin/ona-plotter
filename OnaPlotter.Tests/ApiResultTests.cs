using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

public class ApiResultTests
{
    // No answer, or that of a proxy that got none from the server behind it.
    [Test]
    [Arguments(null, true)]
    [Arguments(408, true)]
    [Arguments(409, false)]
    [Arguments(500, false)]
    [Arguments(501, false)]
    [Arguments(502, true)]
    [Arguments(504, true)]
    [Arguments(505, false)]
    [Arguments(519, false)]
    [Arguments(520, true)]
    [Arguments(524, true)]
    [Arguments(525, false)]
    public async Task AWriteMayHaveBeenCarriedOut_WhenNoServerSaidOtherwise(int? status, bool unknown) =>
        await Assert.That(ApiResult.IsNoAnswer(status)).IsEqualTo(unknown);

    // A server may send a blank error text, which is none.
    [Test]
    public async Task ARefusalWithoutAText_StillSaysSo()
    {
        var result = ResourceWriteResult<string>.Failed("sent", null, 400);

        await Assert.That((result.Outcome, result.Error)).IsEqualTo((WriteOutcome.Refused, "server rejected"));
    }
}
