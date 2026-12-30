using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// <see cref="IPopupFrame"/> in the browser: <c>js/gl/glPopup.js</c>
/// (<see cref="ModuleLoader"/>), loaded when attached. Once loaded it watches
/// the popup host (<c>[data-ona-popup-host]</c>) in the viewport of the map it
/// was made for and reports each box's size and the HUD bands; until then
/// nothing is measured, so nothing is placed.
/// A place is one call of numbers, no allocation.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class GlPopupFrame : IPopupFrame
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glPopup";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glPopup.js";

    /// <summary>The module's functions; the first <c>int</c> is the watch's
    /// id.</summary>
    internal sealed record Functions(Func<string, Action<int, double, double>, Action, int> Watch, Action<int, Span<double>> ReadHud,
        Action<int, int, double, double, double, int> Place, Action<int> Unwatch);

    private readonly string _elementId;
    private readonly ILogger _logger;
    private readonly ModuleLoader _modules;
    private readonly Functions _js;
    private readonly PageAttachment _watch;
    private readonly double[] _bands = new double[HudBands.Count * HudBands.Stride];
    // Set before the watch is asked for.
    private IPopupSizeSink _sink = null!;

    /// <param name="elementId">The element the page mounted the map in.</param>
    /// <param name="logger">Where a failed load is reported.</param>
    public GlPopupFrame(string elementId, ILogger logger)
        : this(elementId, logger, PageModules.Loader, new(Watch: WatchJs, ReadHud: ReadHudJs, Place: PlaceJs, Unwatch: UnwatchJs))
    {
    }

    internal GlPopupFrame(string elementId, ILogger logger, ModuleLoader modules, Functions js)
    {
        _elementId = elementId;
        _logger = logger;
        _modules = modules;
        _js = js;
        _watch = new PageAttachment(Watch, js.Unwatch);
    }

    public void Attach(IPopupSizeSink sink)
    {
        _sink = sink;
        // A failed start leaves the chart's popups unplaced (hidden): the
        // helm still has the layers panel.
        _ = _modules.Start(ModuleName, ModulePath, _logger, "the popup frame", OnLoaded);
    }

    public void Place(int id, in PopupBox box)
    {
        if (_watch.Id != 0) _js.Place(_watch.Id, id, box.X, box.Y, box.TipX, (int)box.Side);
    }

    public void Dispose() => _watch.Dispose();

    private void OnLoaded()
    {
        _watch.Attach();
        OnHudChanged();
    }

    private int Watch()
    {
        int id = _js.Watch(_elementId, _sink.OnBoxSize, OnHudChanged);
        if (id == 0) _logger.LogWarning("[map] the popup frame found no popup host; the chart shows no popups");
        return id;
    }

    // The page says that the bands changed, C# takes them: a callback has at
    // most three arguments. One before the watch's id is known is dropped
    // for the read once it is.
    private void OnHudChanged()
    {
        if (_watch.Id == 0) return;
        _js.ReadHud(_watch.Id, _bands);
        _sink.OnHudBands(_bands);
    }

    [JSImport("watch", ModuleName)]
    private static partial int WatchJs(string elementId,
        [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number, JSType.Number>>] Action<int, double, double> onSize,
        [JSMarshalAs<JSType.Function>] Action onHud);

    [JSImport("readHud", ModuleName)]
    private static partial void ReadHudJs(int watch, [JSMarshalAs<JSType.MemoryView>] Span<double> bands);

    [JSImport("place", ModuleName)]
    private static partial void PlaceJs(int watch, int id, double x, double y, double tipX, int side);

    [JSImport("unwatch", ModuleName)]
    private static partial void UnwatchJs(int watch);
}
