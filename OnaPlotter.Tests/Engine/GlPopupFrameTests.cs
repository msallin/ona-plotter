using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>The popup frame on the page: what the page measures reaches the
/// popup layer, and the places it answers with reach the page.</summary>
[SupportedOSPlatform("browser")]
public class GlPopupFrameTests
{
    private static readonly PopupBox Box = new(10, 20, 30, PopupSide.Below);

    /// <summary>js/gl/glPopup.js: one watch, its bands and the places.</summary>
    private sealed class Page
    {
        public int Id { get; set; } = 6;
        public double Depth { get; set; } = 40;
        public bool TellsAtOnce { get; init; }
        public string? Element { get; private set; }
        public List<string> Placed { get; } = [];
        public List<int> Unwatched { get; } = [];
        public Action<int, double, double> OnSize { get; private set; } = (_, _, _) => { };
        public Action OnHud { get; private set; } = () => { };

        public GlPopupFrame.Functions Functions => new(
            Watch: (element, onSize, onHud) =>
            {
                (Element, OnSize, OnHud) = (element, onSize, onHud);
                if (TellsAtOnce) onHud();
                return Id;
            },
            ReadHud: (watch, bands) => bands.Fill(watch * Depth),
            Place: (watch, id, x, y, tipX, side) => Placed.Add($"{watch} {id} {x} {y} {tipX} {side}"),
            Unwatch: Unwatched.Add);
    }

    private sealed class Sink : IPopupSizeSink
    {
        public List<string> Sizes { get; } = [];
        public List<double[]> Bands { get; } = [];
        public void OnBoxSize(int id, double width, double height) => Sizes.Add($"{id} {width} {height}");
        public void OnHudBands(ReadOnlySpan<double> bands) => Bands.Add(bands.ToArray());
    }

    private readonly HeldModules _modules = new();
    private readonly RecordingLogger<GlPopupFrameTests> _log = new();
    private readonly Sink _sink = new();

    private GlPopupFrame Attached(Page page)
    {
        var frame = new GlPopupFrame("mapDiv", _log, _modules.Loader, page.Functions);
        frame.Attach(_sink);
        return frame;
    }

    [Test]
    [Arguments(false)]
    // The page may tell of its bands before it has answered the watch's id.
    [Arguments(true)]
    public async Task The_Bands_Are_Read_Once_The_Watch_Is_On_And_When_They_Change(bool tellsAtOnce)
    {
        var page = new Page { TellsAtOnce = tellsAtOnce };
        Attached(page);
        await Assert.That(page.Element).IsNull();

        _modules.Arrive();
        page.Depth = 50;
        page.OnHud();

        await Assert.That(page.Element).IsEqualTo("mapDiv");
        await Assert.That(_sink.Bands.Select(b => b[^1])).IsEquivalentTo([240.0, 300], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(_sink.Bands[0].Length).IsEqualTo(HudBands.Count * HudBands.Stride);
    }

    [Test]
    public async Task Boxes_Are_Measured_And_Placed_From_The_Modules_Arrival_To_The_Frames_End()
    {
        var page = new Page();
        var frame = Attached(page);
        frame.Place(1, Box);
        _modules.Arrive();

        page.OnSize(1, 200, 80);
        frame.Place(1, Box);
        frame.Dispose();
        frame.Place(1, Box);
        page.OnHud();

        await Assert.That(_sink.Sizes).IsEquivalentTo(["1 200 80"]);
        await Assert.That(page.Placed).IsEquivalentTo([$"6 1 10 20 30 {(int)PopupSide.Below}"]);
        await Assert.That(page.Unwatched).IsEquivalentTo([6]);
        await Assert.That(_sink.Bands.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Without_A_Popup_Host_Nothing_Is_Placed_And_The_Log_Says_So()
    {
        var page = new Page { Id = 0 };
        var frame = Attached(page);
        _modules.Arrive();
        frame.Place(1, Box);

        await Assert.That(page.Placed).IsEmpty();
        await Assert.That(_sink.Bands).IsEmpty();
        await Assert.That(_log.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
    }
}
