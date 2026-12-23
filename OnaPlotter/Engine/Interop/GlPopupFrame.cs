using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// <see cref="IPopupFrame"/> in the browser: <c>js/gl/glPopup.js</c>
/// (<see cref="PageModules"/>), imported when attached. Once loaded it watches
/// the popup host (<c>[data-ona-popup-host]</c>) in the viewport of the map it
/// was made for and reports each box's size and the HUD bands; until then
/// nothing is measured, so nothing is placed.
/// A place is one call of numbers, no allocation.
/// </summary>
[SupportedOSPlatform("browser")]
public sealed partial class GlPopupFrame : IPopupFrame
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glPopup";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glPopup.js";

    private readonly string _elementId;
    private readonly ILogger _logger;
    private IPopupSizeSink? _sink;
    // The watch's id in the module, 0 until it started.
    private int _id;
    private readonly double[] _bands = new double[HudBands.Count * HudBands.Stride];
    private bool _disposed;

    /// <param name="elementId">The element the page mounted the map in.</param>
    /// <param name="logger">Where a failed import is reported.</param>
    public GlPopupFrame(string elementId, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(elementId);
        _elementId = elementId;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public void Attach(IPopupSizeSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (_sink is not null || _disposed) return;
        _sink = sink;
        // A failed start leaves the chart's popups unplaced (hidden): the
        // helm still has the layers panel.
        _ = PageModules.Start(ModuleName, ModulePath, _logger, "the popup frame", Watch);
    }

    public void Place(int id, in PopupBox box)
    {
        if (_id != 0) PlaceJs(_id, id, box.X, box.Y, box.TipX, (int)box.Side);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_id != 0) UnwatchJs(_id);
        _id = 0;
    }

    private void Watch()
    {
        if (_disposed) return;
        int id = WatchJs(_elementId, _sink!.OnBoxSize, OnHudChanged);
        if (id == 0)
        {
            _logger.LogWarning("[map] the popup frame found no popup host; the GL chart shows no popups");
            return;
        }
        _id = id;
        OnHudChanged();
    }

    // The page says that the bands changed, C# takes them: a callback has at
    // most three arguments. One before the watch's id is known is dropped
    // for the read once it is.
    private void OnHudChanged()
    {
        if (_id == 0) return;
        ReadHudJs(_id, _bands);
        _sink!.OnHudBands(_bands);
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
