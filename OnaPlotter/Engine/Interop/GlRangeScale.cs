using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using OnaPlotter.Engine.Layers.OwnShip;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// <see cref="IRangeScaleChip"/> in the browser: <c>js/gl/glRangeScale.js</c>
/// (<see cref="ModuleLoader"/>), loaded when made and mounted on the map
/// once loaded. Until then it keeps the latest reading and hide flag
/// and sends them on mount; a show or fade asked for before then is moot
/// (the chip is not on the page yet).
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class GlRangeScale : IRangeScaleChip
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "glRangeScale";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/gl/glRangeScale.js";

    /// <summary>The module's functions; the <c>int</c> is the chip's id.</summary>
    internal sealed record Functions(Func<string, int> Mount, Action<int, string, double, double> Update, Action<int> Show,
        Action<int, double> Linger, Action<int, bool> SetHidden, Action<int> Unmount);

    private readonly string _elementId;
    private readonly ILogger _logger;
    private readonly Functions _js;
    private readonly PageAttachment _chip;
    private string _label = "";
    private double _widthPx;
    private double _zoom;
    private bool _hidden;

    /// <param name="elementId">The page's element the map draws in.</param>
    /// <param name="logger">Where a failed load is reported; the chart
    /// then has no chip.</param>
    public GlRangeScale(string elementId, ILogger logger)
        : this(elementId, logger, PageModules.Loader, new(Mount: MountJs, Update: UpdateJs, Show: ShowJs, Linger: LingerJs,
            SetHidden: SetHiddenJs, Unmount: UnmountJs))
    {
    }

    internal GlRangeScale(string elementId, ILogger logger, ModuleLoader modules, Functions js)
    {
        _elementId = elementId;
        _logger = logger;
        _js = js;
        _chip = new PageAttachment(Mount, js.Unmount);
        _ = modules.Start(ModuleName, ModulePath, logger, "the range-scale chip", OnLoaded);
    }

    public void Update(string label, double widthPx, double zoom)
    {
        _label = label;
        _widthPx = widthPx;
        _zoom = zoom;
        if (_chip.Id != 0) _js.Update(_chip.Id, label, widthPx, zoom);
    }

    public void Show()
    {
        if (_chip.Id != 0) _js.Show(_chip.Id);
    }

    public void Linger(double ms)
    {
        if (_chip.Id != 0) _js.Linger(_chip.Id, ms);
    }

    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        if (_chip.Id != 0) _js.SetHidden(_chip.Id, hidden);
    }

    public void Dispose() => _chip.Dispose();

    private void OnLoaded()
    {
        if (!_chip.Attach()) return;
        _js.Update(_chip.Id, _label, _widthPx, _zoom);
        if (_hidden) _js.SetHidden(_chip.Id, true);
    }

    private int Mount()
    {
        int id = _js.Mount(_elementId);
        if (id == 0)
            _logger.LogWarning("[map] the range-scale chip found no #{Element} to join; the chart shows none", _elementId);
        return id;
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
