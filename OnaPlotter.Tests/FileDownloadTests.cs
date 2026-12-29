using Bunit;
using Microsoft.JSInterop;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class FileDownloadTests
{
    [Test]
    [Arguments("Dock", "Dock.gpx")]
    [Arguments("Trip 2026-05-01 14:30", "Trip 2026-05-01 14_30.gpx")]
    [Arguments("in/out\\back", "in_out_back.gpx")]
    [Arguments("  a_b-c.d  ", "a_b-c_d.gpx")]
    [Arguments("Zürich", "Zürich.gpx")]
    [Arguments("", "resource.gpx")]
    [Arguments("   ", "resource.gpx")]
    public async Task The_File_Is_Named_So_That_Every_Save_Dialog_Takes_It(string name, string expected)
    {
        await Assert.That(FileDownload.FileName(name, "gpx")).IsEqualTo(expected);
    }

    [Test]
    public async Task Two_Downloads_Import_The_Script_Once()
    {
        using var ctx = new BunitContext();
        var script = ctx.JSInterop.SetupModule("./js/platform/fileTransfer.js");
        script.Mode = JSRuntimeMode.Loose;
        var downloads = new FileDownload(ctx.JSInterop.JSRuntime);

        var first = await downloads.SaveAsync("Dock", "gpx", "<gpx/>");
        await downloads.SaveAsync("Buoy", "geojson", "{}");

        await Assert.That(first).IsEqualTo("Dock.gpx");
        await Assert.That(ctx.JSInterop.Invocations["import"].Count).IsEqualTo(1);
        await Assert.That(script.Invocations["triggerFileDownload"].Select(i => i.Arguments[0]))
            .IsEquivalentTo(new object?[] { "Dock.gpx", "Buoy.geojson" });
    }

    [Test]
    public async Task On_A_Page_That_Is_Going_Nothing_Is_Saved_Or_Thrown()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.SetupModule("./js/platform/fileTransfer.js")
            .SetupVoid("triggerFileDownload", _ => true).SetException(new JSDisconnectedException("gone"));

        await Assert.That(await new FileDownload(ctx.JSInterop.JSRuntime).SaveAsync("Dock", "gpx", "<gpx/>")).IsNull();
    }
}
