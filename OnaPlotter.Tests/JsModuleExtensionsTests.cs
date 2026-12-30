using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>A component that is torn down lets go of its module quietly; a
/// fault of the module itself still reaches it.</summary>
public class JsModuleExtensionsTests
{
    private static async Task UseAsync(IJSObjectReference? module, bool release)
    {
        if (release) await module.DisposeQuietlyAsync();
        else await module.InvokeVoidQuietAsync("detach", 3);
    }

    public static IEnumerable<(Func<Exception> Gone, bool Release)> PageGone() =>
        from release in new[] { false, true }
        from gone in new Func<Exception>[] { () => new JSDisconnectedException("gone"), () => new ObjectDisposedException("module") }
        select (gone, release);

    [Test]
    [MethodDataSource(nameof(PageGone))]
    public async Task A_Page_That_Is_Gone_Is_No_Fault(Func<Exception> gone, bool release)
    {
        int asked = 0;
        var js = new ScriptedJs((_, _) =>
        {
            asked++;
            throw gone();
        });

        await UseAsync(js.Module, release);

        await Assert.That(asked).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Fault_Of_The_Module_Reaches_The_Caller(bool release)
    {
        var js = new ScriptedJs((_, _) => throw new JSException("no observer"));

        await Assert.That(async () => await UseAsync(js.Module, release)).Throws<JSException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Without_A_Module_There_Is_Nothing_To_Do(bool release)
    {
        await Assert.That(async () => await UseAsync(null, release)).ThrowsNothing();
    }
}
