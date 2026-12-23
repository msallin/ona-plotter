using System.Text.Json;
using Microsoft.JSInterop;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// Pins the JS radar host: the start payload handed to
/// <c>startRadarOverlay</c> (including the sparse-spoke flag and the
/// callback reference), what a start reports when nothing could be
/// opened, and the spoke-stream state callback.
/// </summary>
public class JsRadarOverlayHostTests
{
    private static RadarOverlayStartConfig Cfg(bool sparse = false, bool clutter = false) => new(
        RadarId: "nav1",
        SpokeDataUrl: "wss://boat.local/signalk/v2/api/vessels/self/radars/nav1/spokes",
        SpokesPerRevolution: 2048,
        MaxSpokeLength: 1024,
        Range: 1852,
        Legend: null,
        Opacity: 0.5,
        UseWireBearing: true,
        HasSparseSpokes: sparse,
        ClutterFilter: clutter);

    private static object? Field(object payload, string name) =>
        payload.GetType().GetProperty(name)!.GetValue(payload);

    [Test]
    public async Task Start_Without_Module_Reports_Not_Started()
    {
        using var host = new JsRadarOverlayHost();
        await Assert.That(await host.StartOverlayAsync(Cfg())).IsFalse();
    }

    [Test]
    public async Task Start_Forwards_The_Config_And_A_Callback_Reference()
    {
        var js = new RecordingJsRef();
        js.Returns["startRadarOverlay"] = true;
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);

        bool started = await host.StartOverlayAsync(Cfg(sparse: true, clutter: true));

        await Assert.That(started).IsTrue();
        var (id, args) = js.Calls.Single();
        await Assert.That(id).IsEqualTo("startRadarOverlay");
        var payload = args[0]!;
        await Assert.That(Field(payload, "radarId")).IsEqualTo("nav1");
        await Assert.That(Field(payload, "spokesPerRevolution")).IsEqualTo(2048);
        await Assert.That(Field(payload, "maxSpokeLength")).IsEqualTo(1024);
        await Assert.That(Field(payload, "range")).IsEqualTo(1852);
        await Assert.That((bool)Field(payload, "useWireBearing")!).IsTrue();
        await Assert.That((bool)Field(payload, "hasSparseSpokes")!).IsTrue();
        await Assert.That((bool)Field(payload, "clutterFilter")!).IsTrue();
        var callback = (DotNetObjectReference<JsRadarOverlayHost>)Field(payload, "host")!;
        await Assert.That(ReferenceEquals(callback.Value, host)).IsTrue();
    }

    [Test]
    public async Task Start_Sends_The_Legend_As_The_Script_Reads_It()
    {
        var js = new RecordingJsRef();
        js.Returns["startRadarOverlay"] = true;
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);
        var legend = new RadarLegend
        {
            Pixels = [new LegendPixel { Type = "normal", Color = new RadarColor(0x12, 0xAB, 0x03, 0x80) }],
            MediumReturn = 7,
        };

        await host.StartOverlayAsync(Cfg() with { Legend = legend });

        // JS interop serialises its arguments with the web defaults.
        var sent = JsonSerializer.SerializeToElement(Field(js.Calls.Single().args[0]!, "legend"), JsonSerializerOptions.Web);
        await Assert.That(sent.GetProperty("mediumReturn").GetInt32()).IsEqualTo(7);
        var pixel = sent.GetProperty("pixels")[0];
        await Assert.That(pixel.GetProperty("type").GetString()).IsEqualTo("normal");
        await Assert.That(pixel.GetProperty("color").GetString()).IsEqualTo("#12AB0380");
    }

    [Test]
    public async Task Start_Reuses_One_Callback_Reference()
    {
        var js = new RecordingJsRef();
        js.Returns["startRadarOverlay"] = true;
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);

        await host.StartOverlayAsync(Cfg());
        await host.StartOverlayAsync(Cfg() with { RadarId = "nav2" });

        await Assert.That(ReferenceEquals(Field(js.Calls[0].args[0]!, "host"), Field(js.Calls[1].args[0]!, "host"))).IsTrue();
    }

    [Test]
    public async Task Start_Map_Not_Ready_Reports_Not_Started()
    {
        var js = new RecordingJsRef();
        js.Returns["startRadarOverlay"] = false;
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);

        await Assert.That(await host.StartOverlayAsync(Cfg())).IsFalse();
    }

    [Test]
    public async Task Start_Page_Gone_Reports_Not_Started()
    {
        var js = new RecordingJsRef();
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);

        js.ThrowDisconnectedNext = true;
        await Assert.That(await host.StartOverlayAsync(Cfg())).IsFalse();
        js.ThrowDisposedNext = true;
        await Assert.That(await host.StartOverlayAsync(Cfg())).IsFalse();
    }

    [Test]
    public async Task Start_Js_Error_Surfaces_As_RadarOverlayException()
    {
        var js = new RecordingJsRef { ThrowJsExceptionNext = true };
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);

        await Assert.That(async () => await host.StartOverlayAsync(Cfg())).Throws<RadarOverlayException>();
    }

    [Test]
    public async Task Stop_And_Range_Swallow_A_Gone_Page()
    {
        var js = new RecordingJsRef();
        using var host = new JsRadarOverlayHost();
        host.SetModule(js);

        js.ThrowDisposedNext = true;
        await host.StopOverlayAsync("nav1");
        js.ThrowJsExceptionNext = true;
        // A range the JS layer didn't take reports false so the manager
        // pushes it again; a delivered one reports true.
        await Assert.That(await host.UpdateRangeAsync("nav1", 3704)).IsFalse();
        await Assert.That(await host.UpdateRangeAsync("nav1", 5556)).IsTrue();

        await Assert.That(js.Calls.Select(c => c.id)).IsEquivalentTo(["stopRadarOverlay", "updateRadarRange", "updateRadarRange"]);
        await Assert.That(js.Calls[2].args).IsEquivalentTo(new object?[] { "nav1", 5556 });
    }

    [Test]
    public async Task Range_Without_A_Module_Is_Not_Delivered()
    {
        using var host = new JsRadarOverlayHost();
        await Assert.That(await host.UpdateRangeAsync("nav1", 3704)).IsFalse();
    }

    [Test]
    public async Task Js_Stream_State_Raises_The_Event()
    {
        using var host = new JsRadarOverlayHost();
        var seen = new List<(string, string)>();
        host.SpokeStreamStateChanged += (id, state) => seen.Add((id, state));

        host.OnSpokeStreamState("nav1", SpokeStreamState.Stale);

        await Assert.That(seen).IsEquivalentTo([("nav1", "stale")]);
    }
}
