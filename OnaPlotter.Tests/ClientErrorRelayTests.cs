using System.Text.Json;
using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class ClientErrorRelayTests
{
    private const string Report = "__onaErrorRelay.report";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Report_HandsTheBootstrapAMessageAndAStack(bool hasException)
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var exception = hasException ? new InvalidOperationException("boom") : null;

        var sent = await new ClientErrorRelay(ctx.JSInterop.JSRuntime).ReportAsync("it failed", exception);

        await Assert.That(sent).IsTrue();
        var argument = ctx.JSInterop.Invocations[Report].Single().Arguments.Single();
        // As the runtime writes an argument to the page: camelCase.
        await Assert.That(JsonSerializer.Serialize(argument, JsonSerializerOptions.Web)).IsEqualTo(
            JsonSerializer.Serialize(new { message = "it failed", stack = exception?.ToString() ?? "" }));
    }

    [Test]
    public async Task Report_WithoutTheBootstrap_IsFalse()
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.SetupVoid(Report, _ => true).SetException(new JSException("not there"));

        await Assert.That(await new ClientErrorRelay(ctx.JSInterop.JSRuntime).ReportAsync("it failed")).IsFalse();
    }
}
