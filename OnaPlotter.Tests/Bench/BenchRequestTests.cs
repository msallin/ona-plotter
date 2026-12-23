using OnaPlotter.Services.Bench;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins the bench URL contract (<c>?bench=loop|soak|ctxloss&amp;device=&amp;run=</c>)
/// that the helm iPad and Pi bookmarks and docs/bakeoff/README.md use.
/// </summary>
public class BenchRequestTests
{
    private static BenchRequest? Parse(string query) => BenchRequest.FromUri("https://boat.local/history" + query);

    [Test]
    [Arguments("?bench=loop", BenchRunMode.Loop)]
    [Arguments("?bench=soak", BenchRunMode.Soak)]
    [Arguments("?bench=ctxloss", BenchRunMode.CtxLoss)]
    [Arguments("?bench=LOOP", BenchRunMode.Loop)]
    [Arguments("?bench=%20soak%20", BenchRunMode.Soak)]
    public async Task Modes_Are_The_Json_Spellings_Any_Case(string query, BenchRunMode mode)
    {
        await Assert.That(Parse(query)!.Mode).IsEqualTo(mode);
    }

    [Test]
    [Arguments("")]
    [Arguments("?bench=")]
    [Arguments("?bench=fast")]
    [Arguments("?device=helm-ipad")]
    [Arguments("?benchmark=loop")]
    public async Task No_Or_Unknown_Mode_Is_No_Run(string query)
    {
        await Assert.That(Parse(query)).IsNull();
    }

    [Test]
    public async Task Not_An_Absolute_Address_Is_No_Run()
    {
        await Assert.That(BenchRequest.FromUri("history?bench=loop")).IsNull();
        await Assert.That(BenchRequest.FromUri("")).IsNull();
    }

    [Test]
    public async Task Defaults_Are_Device_Unknown_And_Run_One()
    {
        await Assert.That(Parse("?bench=loop")).IsEqualTo(new BenchRequest(BenchRunMode.Loop, "unknown", 1));
    }

    [Test]
    public async Task The_Helm_Ipad_Bookmark()
    {
        // Real use: the second of three loop runs on the helm iPad.
        await Assert.That(Parse("?bench=loop&device=helm-ipad&run=2"))
            .IsEqualTo(new BenchRequest(BenchRunMode.Loop, "helm-ipad", 2));
    }

    [Test]
    [Arguments("Helm iPad!", "helm-ipad")]
    [Arguments("pi4", "pi4")]
    [Arguments("  Pi 4 / kiosk ", "pi-4-kiosk")]
    [Arguments("desktop_1.2", "desktop_1.2")]
    [Arguments("---", "unknown")]
    [Arguments("helm-", "helm")]
    [Arguments("!!!", "unknown")]
    [Arguments("%20", "unknown")]
    [Arguments("a%2Fb", "a-b")]
    public async Task Device_Names_Are_File_Name_Safe(string device, string expected)
    {
        await Assert.That(Parse($"?bench=loop&device={device}")!.Device).IsEqualTo(expected);
    }

    [Test]
    public async Task A_Long_Device_Name_Is_Cut_To_Forty_Characters()
    {
        var device = Parse($"?bench=loop&device={new string('x', 41)}")!.Device;
        await Assert.That(device.Length).IsEqualTo(BenchRequest.MaxDeviceLength);
    }

    [Test]
    [Arguments("1", 1)]
    [Arguments("3", 3)]
    [Arguments("99", 99)]
    [Arguments("100", 1)]
    [Arguments("0", 1)]
    [Arguments("-1", 1)]
    [Arguments("+2", 1)]
    [Arguments("two", 1)]
    [Arguments("2147483648", 1)]
    public async Task Run_Is_One_To_Ninety_Nine_Else_One(string run, int expected)
    {
        await Assert.That(Parse($"?bench=loop&run={run}")!.Run).IsEqualTo(expected);
    }
}
