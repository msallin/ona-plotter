using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Layers.OwnShip;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// <see cref="IRangeScaleChip"/> in the browser: <c>js/gl/glRangeScale.js</c>
/// (<see cref="PageModules"/>), imported when made and mounted on the map
/// once loaded. Until then it keeps the latest reading and hide flag
/// and sends them on mount; a show or fade asked for before then is moot
/// (the chip is not on the page yet).
/// </summary>
[SupportedOSPlatform("browser")]
public sealed partial class GlRangeScale : IRangeScaleChip
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glRangeScale";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glRangeScale.js";

    private readonly string _elementId;
    private readonly ILogger _logger;
    private string _label = "";
    private double _widthPx;
    private double _zoom;
    private bool _hidden;
    // The chip's id in the module (glRangeScale.js), 0 until mounted.
    private int _id;
    private bool _disposed;

    /// <param name="elementId">The page's element the map draws in.</param>
    /// <param name="logger">Where a failed import is reported; the chart
    /// then has no chip.</param>
    public GlRangeScale(string elementId, ILogger logger)
    {
        _elementId = elementId ?? throw new ArgumentNullException(nameof(elementId));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ = PageModules.Start(ModuleName, ModulePath, logger, "the range-scale chip", Mount);
    }

    public void Update(string label, double widthPx, double zoom)
    {
        _label = label;
        _widthPx = widthPx;
        _zoom = zoom;
        if (_id != 0) UpdateJs(_id, label, widthPx, zoom);
    }

    public void Show()
    {
        if (_id != 0) ShowJs(_id);
    }

    public void Linger(double ms)
    {
        if (_id != 0) LingerJs(_id, ms);
    }

    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        if (_id != 0) SetHiddenJs(_id, hidden);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_id != 0) UnmountJs(_id);
        _id = 0;
    }

    private void Mount()
    {
        if (_disposed) return;
        _id = MountJs(_elementId);
        if (_id == 0)
        {
            _logger.LogWarning("[map] the range-scale chip found no #{Element} to join; the chart shows none", _elementId);
            return;
        }
        UpdateJs(_id, _label, _widthPx, _zoom);
        if (_hidden) SetHiddenJs(_id, true);
    }

    [JSImport("mount", ModuleName)]
    private static partial int MountJs(string elementId);

    [JSImport("update", ModuleName)]
    private static partial void UpdateJs(int id, string label, double widthPx, double zoom);

    [JSImport("show", ModuleName)]
    private static partial void ShowJs(int id);

    [JSImport("linger", ModuleName)]
    private static partial void LingerJs(int id, double ms);

    [JSImport("setHidden", ModuleName)]
    private static partial void SetHiddenJs(int id, bool hidden);

    [JSImport("unmount", ModuleName)]
    private static partial void UnmountJs(int id);
}
