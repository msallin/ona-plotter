using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// <see cref="IGlBridge"/> over <c>wwwroot/js/gl/glInterop.js</c> with the
/// <c>[JSImport]</c> generator: synchronous calls, numbers and spans
/// without JSON, a span crossing as a <c>MemoryView</c> over WASM memory
/// (JS reads it during the call). The camera crosses as seven numbers
/// rather than a span: a <c>MemoryView</c> is a JS object, and the camera
/// is the one thing that crosses every moving frame.
/// <para>Browser only: nothing in the tests may reference this file
/// (CA1416 is an error); tests use <see cref="IGlBridge"/> fakes.</para>
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed partial class GlBridge : IGlBridge
{
    /// <summary>The <c>[JSImport]</c> module name.</summary>
    public const string ModuleName = "gl";

    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "js/gl/glInterop.js";

    // The module is imported, and the exports handed to it, once per app:
    // a cold import is shared by every map that starts during it.
    private static Task? s_module;

    private readonly int _renderer;
    private readonly FailureLog _failures;
    private IGlRendererEvents? _events;

    private GlBridge(int renderer, ILogger logger)
    {
        _renderer = renderer;
        _failures = new FailureLog(logger);
    }

    /// <summary>Imports the renderer module once per app (handing it the
    /// <c>[JSExport]</c>s), then creates a renderer with its own WebGL2
    /// context for one map. Throws a <c>JSException</c> when the module does
    /// not load. The next map waits again for an import that took longer
    /// than <paramref name="importTimeout"/>, and asks again for one that
    /// failed (<see cref="ModuleImport"/>).</summary>
    /// <param name="moduleUrl">Absolute URL of <see cref="ModulePath"/>.</param>
    /// <param name="importTimeout">Longest wait for the module.</param>
    /// <exception cref="WebGlUnavailableException">The browser gives no
    /// fitting context.</exception>
    public static async Task<GlBridge> LoadAsync(string moduleUrl, ILogger logger, TimeSpan importTimeout)
    {
        var module = s_module ??= ImportAsync(moduleUrl);
        try
        {
            await module.WaitAsync(importTimeout);
        }
        catch
        {
            if (ReferenceEquals(s_module, module)) s_module = null;
            throw;
        }
        try
        {
            return new GlBridge(CreateRendererJs(), logger);
        }
        catch (JSException ex)
        {
            throw new WebGlUnavailableException(ex);
        }
    }

    private static async Task ImportAsync(string moduleUrl)
    {
        await ModuleImport.ImportAsync(ModuleName, moduleUrl);
        await ConnectJs("OnaPlotter.dll");
    }

    public void Connect(IGlRendererEvents events)
    {
        _events = events;
        GlExports.Target = events;
        GlExports.Failures = _failures;
    }

    /// <summary>Stops routing events to this bridge's engine, unless
    /// another map's engine took over meanwhile.</summary>
    public void Disconnect()
    {
        if (_events is not null && ReferenceEquals(GlExports.Target, _events))
        {
            GlExports.Target = null;
            GlExports.Failures = null;
        }
        _events = null;
    }

    public void Mount(string elementId) => MountJs(_renderer, elementId);

    public void Unmount() => UnmountJs(_renderer);

    public double Now() => NowJs();

    public void MeasureViewport(Span<double> sizeOut) => MeasureViewportJs(_renderer, sizeOut);

    public void SetCamera(ReadOnlySpan<double> e) =>
        SetCameraJs(_renderer, e[CameraExport.CenterX], e[CameraExport.CenterY], e[CameraExport.Scale], e[CameraExport.Sin],
            e[CameraExport.Cos], e[CameraExport.ViewportWidth], e[CameraExport.ViewportHeight]);

    public void UploadBatch(int handle, BatchKind kind, SceneSlot slot, int coverageGroup, WorldPoint origin,
        ReadOnlySpan<byte> records) =>
        UploadBatchJs(_renderer, handle, (int)kind, (int)slot, coverageGroup, origin.X, origin.Y, Writable(records));

    public void MoveBatch(int handle, WorldPoint origin) => MoveBatchJs(_renderer, handle, origin.X, origin.Y);

    public void RemoveBatch(int handle) => RemoveBatchJs(_renderer, handle);

    public void SetDrawOrder(ReadOnlySpan<int> handles) => SetDrawOrderJs(_renderer, Writable(handles));

    public void Draw() => DrawJs(_renderer);

    public void RequestFrame() => RequestFrameJs(_renderer);

    public void ArmWake(double delayMs) => ArmWakeJs(_renderer, delayMs);

    public void ClearWake() => ClearWakeJs(_renderer);

    public void AddSource(int source, string urlTemplate, TileSourceKind kind) => AddSourceJs(_renderer, source, urlTemplate, (int)kind);

    public void RemoveSource(int source) => RemoveSourceJs(_renderer, source);

    public void RequestTiles(ReadOnlySpan<int> requests) => RequestTilesJs(_renderer, Writable(requests));

    public void CancelTiles(ReadOnlySpan<int> ids) => CancelTilesJs(_renderer, Writable(ids));

    public void FreeTiles(ReadOnlySpan<int> ids) => FreeTilesJs(_renderer, Writable(ids));

    public bool TakeTileBytes(int id, Span<byte> into) => TakeTileBytesJs(_renderer, id, into);

    public bool BuildSprites(double devicePixelRatio, bool reset, ReadOnlySpan<double> sprites,
        ReadOnlySpan<double> layout) =>
        BuildSpritesJs(_renderer, devicePixelRatio, reset, Writable(sprites), Writable(layout));

    public int MaxAtlasSize() => MaxAtlasSizeJs(_renderer);

    public void MeasureLabels(double devicePixelRatio, string fontFamily, ReadOnlySpan<double> looks, string[] texts,
        ReadOnlySpan<double> lookOf, int count, Span<double> sizesOut) =>
        MeasureLabelsJs(_renderer, devicePixelRatio, fontFamily, Writable(looks), texts, Writable(lookOf), count, sizesOut);

    public void DrawLabels(int atlas, double devicePixelRatio, string fontFamily, ReadOnlySpan<double> looks, string[] texts,
        ReadOnlySpan<double> placements, int count, int atlasWidth, int atlasHeight, bool reset) =>
        DrawLabelsJs(_renderer, atlas, devicePixelRatio, fontFamily, Writable(looks), texts, Writable(placements), count,
            atlasWidth, atlasHeight, reset);

    public int MaxTextureSize() => MaxTextureSizeJs(_renderer);

    public bool CreateTexture(int texture, int width, int height, TextureFormat format) =>
        CreateTextureJs(_renderer, texture, width, height, (int)format);

    public void UpdateTextureRows(int texture, int firstRow, int rowCount, ReadOnlySpan<byte> pixels) =>
        UpdateTextureRowsJs(_renderer, texture, firstRow, rowCount, Writable(pixels));

    public void FreeTexture(int texture) => FreeTextureJs(_renderer, texture);

    public void SetSlotColorMatrix(SceneSlot slot, ReadOnlySpan<float> uniforms, int stages, int stamp) =>
        SetSlotColorMatrixJs(_renderer, (int)slot, Writable(uniforms), stages, stamp);

    public int ResolveColor(string cssColor) => ResolveColorJs(_renderer, cssColor);

    public ChartThemeKind PageTheme() => (ChartThemeKind)PageThemeJs(_renderer);

    public void SetChartTheme(ChartThemeKind kind) => SetChartThemeJs(_renderer, kind.CssName());

    public void SetChartRaster(bool raster) => SetChartRasterJs(_renderer, raster);

    public bool PrefersReducedMotion() => PrefersReducedMotionJs(_renderer);

    public void SetTooltip(string? html) => SetTooltipJs(_renderer, html);

    public void PlaceTooltip(double x, double y) => PlaceTooltipJs(_renderer, x, y);

    public void SetInteractive(bool interactive) => SetInteractiveJs(_renderer, interactive);

    public void SetAttribution(string html) => SetAttributionJs(_renderer, html);

    public void SetZoomButtons(bool canZoomIn, bool canZoomOut) => SetZoomButtonsJs(_renderer, canZoomIn, canZoomOut);

    public bool RestoreContext() => RestoreContextJs(_renderer);

    public bool Reinit() => ReinitJs(_renderer);

    // The generator takes Span<T> only; JS never writes into these.
    private static Span<T> Writable<T>(ReadOnlySpan<T> span) =>
        MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(span), span.Length);

    [JSImport("connect", ModuleName)]
    private static partial Task ConnectJs(string assemblyName);

    [JSImport("createRenderer", ModuleName)]
    private static partial int CreateRendererJs();

    [JSImport("mount", ModuleName)]
    private static partial void MountJs(int renderer, string elementId);

    [JSImport("unmount", ModuleName)]
    private static partial void UnmountJs(int renderer);

    [JSImport("now", ModuleName)]
    private static partial double NowJs();

    [JSImport("measureViewport", ModuleName)]
    private static partial void MeasureViewportJs(int renderer, [JSMarshalAs<JSType.MemoryView>] Span<double> sizeOut);

    [JSImport("setCamera", ModuleName)]
    private static partial void SetCameraJs(int renderer, double centerX, double centerY, double scale, double sin, double cos,
        double width, double height);

    [JSImport("uploadBatch", ModuleName)]
    private static partial void UploadBatchJs(int renderer, int handle, int kind, int slot, int coverageGroup, double originX,
        double originY, [JSMarshalAs<JSType.MemoryView>] Span<byte> records);

    [JSImport("moveBatch", ModuleName)]
    private static partial void MoveBatchJs(int renderer, int handle, double originX, double originY);

    [JSImport("removeBatch", ModuleName)]
    private static partial void RemoveBatchJs(int renderer, int handle);

    [JSImport("setDrawOrder", ModuleName)]
    private static partial void SetDrawOrderJs(int renderer, [JSMarshalAs<JSType.MemoryView>] Span<int> handles);

    [JSImport("draw", ModuleName)]
    private static partial void DrawJs(int renderer);

    [JSImport("requestFrame", ModuleName)]
    private static partial void RequestFrameJs(int renderer);

    [JSImport("armWake", ModuleName)]
    private static partial void ArmWakeJs(int renderer, double delayMs);

    [JSImport("clearWake", ModuleName)]
    private static partial void ClearWakeJs(int renderer);

    [JSImport("addSource", ModuleName)]
    private static partial void AddSourceJs(int renderer, int source, string urlTemplate, int kind);

    [JSImport("removeSource", ModuleName)]
    private static partial void RemoveSourceJs(int renderer, int source);

    [JSImport("requestTiles", ModuleName)]
    private static partial void RequestTilesJs(int renderer, [JSMarshalAs<JSType.MemoryView>] Span<int> requests);

    [JSImport("cancelTiles", ModuleName)]
    private static partial void CancelTilesJs(int renderer, [JSMarshalAs<JSType.MemoryView>] Span<int> ids);

    [JSImport("freeTiles", ModuleName)]
    private static partial void FreeTilesJs(int renderer, [JSMarshalAs<JSType.MemoryView>] Span<int> ids);

    [JSImport("takeTileBytes", ModuleName)]
    private static partial bool TakeTileBytesJs(int renderer, int id, [JSMarshalAs<JSType.MemoryView>] Span<byte> into);

    [JSImport("buildSprites", ModuleName)]
    private static partial bool BuildSpritesJs(int renderer, double devicePixelRatio, bool reset,
        [JSMarshalAs<JSType.MemoryView>] Span<double> sprites,
        [JSMarshalAs<JSType.MemoryView>] Span<double> layout);

    [JSImport("maxAtlasSize", ModuleName)]
    private static partial int MaxAtlasSizeJs(int renderer);

    [JSImport("measureLabels", ModuleName)]
    private static partial void MeasureLabelsJs(int renderer, double devicePixelRatio, string fontFamily,
        [JSMarshalAs<JSType.MemoryView>] Span<double> looks,
        [JSMarshalAs<JSType.Array<JSType.String>>] string[] texts,
        [JSMarshalAs<JSType.MemoryView>] Span<double> lookOf, int count,
        [JSMarshalAs<JSType.MemoryView>] Span<double> sizesOut);

    [JSImport("drawLabels", ModuleName)]
    private static partial void DrawLabelsJs(int renderer, int atlas, double devicePixelRatio, string fontFamily,
        [JSMarshalAs<JSType.MemoryView>] Span<double> looks,
        [JSMarshalAs<JSType.Array<JSType.String>>] string[] texts,
        [JSMarshalAs<JSType.MemoryView>] Span<double> placements, int count, int atlasWidth, int atlasHeight, bool reset);

    [JSImport("maxTextureSize", ModuleName)]
    private static partial int MaxTextureSizeJs(int renderer);

    [JSImport("createTexture", ModuleName)]
    private static partial bool CreateTextureJs(int renderer, int texture, int width, int height, int format);

    [JSImport("updateTextureRows", ModuleName)]
    private static partial void UpdateTextureRowsJs(int renderer, int texture, int firstRow, int rowCount,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> pixels);

    [JSImport("freeTexture", ModuleName)]
    private static partial void FreeTextureJs(int renderer, int texture);

    [JSImport("setSlotColorMatrix", ModuleName)]
    private static partial void SetSlotColorMatrixJs(int renderer, int slot, [JSMarshalAs<JSType.MemoryView>] Span<float> uniforms,
        int stages, int stamp);

    [JSImport("pageTheme", ModuleName)]
    private static partial int PageThemeJs(int renderer);

    [JSImport("setChartTheme", ModuleName)]
    private static partial void SetChartThemeJs(int renderer, string theme);

    [JSImport("setChartRaster", ModuleName)]
    private static partial void SetChartRasterJs(int renderer, bool raster);

    [JSImport("prefersReducedMotion", ModuleName)]
    private static partial bool PrefersReducedMotionJs(int renderer);

    [JSImport("resolveColor", ModuleName)]
    private static partial int ResolveColorJs(int renderer, string cssColor);

    [JSImport("setTooltip", ModuleName)]
    private static partial void SetTooltipJs(int renderer, string? html);

    [JSImport("placeTooltip", ModuleName)]
    private static partial void PlaceTooltipJs(int renderer, double x, double y);

    [JSImport("setInteractive", ModuleName)]
    private static partial void SetInteractiveJs(int renderer, bool interactive);

    [JSImport("setAttribution", ModuleName)]
    private static partial void SetAttributionJs(int renderer, string html);

    [JSImport("setZoomButtons", ModuleName)]
    private static partial void SetZoomButtonsJs(int renderer, bool canZoomIn, bool canZoomOut);

    [JSImport("restoreContext", ModuleName)]
    private static partial bool RestoreContextJs(int renderer);

    [JSImport("reinit", ModuleName)]
    private static partial bool ReinitJs(int renderer);
}

/// <summary>
/// The renderer's events into C#: <c>glInterop.js</c> takes these from
/// <c>getDotnetRuntime(0).getAssemblyExports("OnaPlotter.dll")</c> and calls
/// them with numbers only. Each forwards to the one connected
/// <see cref="IGlRendererEvents"/> (the live engine host) and is a JS entry
/// point, so an exception is logged here and never thrown into the
/// renderer's animation frame.
/// </summary>
[SupportedOSPlatform("browser")]
public static partial class GlExports
{
    internal static IGlRendererEvents? Target;
    // The connected bridge's failure log. [JSExport]s are static, so the
    // live map's instances (this and Target) are reached through fields.
    internal static FailureLog? Failures;

    [JSExport]
    public static void Frame(double nowMs)
    {
        try { Target?.OnFrame(nowMs); }
        catch (Exception ex) { Fail(nameof(Frame), ex); }
    }

    [JSExport]
    public static void Wake(double nowMs)
    {
        try { Target?.OnWake(nowMs); }
        catch (Exception ex) { Fail(nameof(Wake), ex); }
    }

    [JSExport]
    public static void NetworkOnline(double nowMs)
    {
        try { Target?.OnNetworkOnline(nowMs); }
        catch (Exception ex) { Fail(nameof(NetworkOnline), ex); }
    }

    [JSExport]
    public static void RendererFailed(double nowMs)
    {
        try { Target?.OnRendererFailed(nowMs); }
        catch (Exception ex) { Fail(nameof(RendererFailed), ex); }
    }

    [JSExport]
    public static void CameraStep(double lat, double lon, double zoom, double bearingDeg)
    {
        try { Target?.OnCameraStep(lat, lon, zoom, bearingDeg); }
        catch (Exception ex) { Fail(nameof(CameraStep), ex); }
    }

    [JSExport]
    public static void CameraEnd()
    {
        try { Target?.OnCameraEnd(); }
        catch (Exception ex) { Fail(nameof(CameraEnd), ex); }
    }

    [JSExport]
    public static void CameraPanBy(double dx, double dy)
    {
        try { Target?.OnCameraPanBy(dx, dy); }
        catch (Exception ex) { Fail(nameof(CameraPanBy), ex); }
    }

    [JSExport]
    public static void CameraJump(double lat, double lon, double zoom)
    {
        try { Target?.OnCameraJump(lat, lon, zoom); }
        catch (Exception ex) { Fail(nameof(CameraJump), ex); }
    }

    [JSExport]
    public static void Pointer(double type, double pointerId, double x, double y, double wheelDelta,
        double timeMs, double buttons, double kind)
    {
        try { Target?.OnPointer(type, pointerId, x, y, wheelDelta, timeMs, buttons, kind); }
        catch (Exception ex) { Fail(nameof(Pointer), ex); }
    }

    [JSExport]
    public static void PointerLeave(double nowMs)
    {
        try { Target?.OnPointerLeave(nowMs); }
        catch (Exception ex) { Fail(nameof(PointerLeave), ex); }
    }

    [JSExport]
    public static void CancelInput(double nowMs)
    {
        try { Target?.OnCancelInput(nowMs); }
        catch (Exception ex) { Fail(nameof(CancelInput), ex); }
    }

    [JSExport]
    public static void Resize(double width, double height, double devicePixelRatio)
    {
        try { Target?.OnResize(width, height, devicePixelRatio); }
        catch (Exception ex) { Fail(nameof(Resize), ex); }
    }

    [JSExport]
    public static void ReducedMotion(bool reduced)
    {
        try { Target?.OnReducedMotion(reduced); }
        catch (Exception ex) { Fail(nameof(ReducedMotion), ex); }
    }

    [JSExport]
    public static void ZoomButton(double direction)
    {
        try { Target?.OnZoomButton(direction); }
        catch (Exception ex) { Fail(nameof(ZoomButton), ex); }
    }

    [JSExport]
    public static void TileLoaded(int id, int widthPx, int heightPx, int page, int pageLayers, double nowMs)
    {
        try { Target?.OnTileLoaded(id, widthPx, heightPx, page, pageLayers, nowMs); }
        catch (Exception ex) { Fail(nameof(TileLoaded), ex); }
    }

    [JSExport]
    public static void TileFailed(int id, int httpStatus, double nowMs)
    {
        try { Target?.OnTileFailed(id, httpStatus, nowMs); }
        catch (Exception ex) { Fail(nameof(TileFailed), ex); }
    }

    [JSExport]
    public static void TileBytesReady(int id, int length, double nowMs)
    {
        try { Target?.OnTileBytesReady(id, length, nowMs); }
        catch (Exception ex) { Fail(nameof(TileBytesReady), ex); }
    }

    [JSExport]
    public static void ContextLost(double nowMs)
    {
        try { Target?.OnContextLost(nowMs); }
        catch (Exception ex) { Fail(nameof(ContextLost), ex); }
    }

    [JSExport]
    public static void ContextRestored(double nowMs)
    {
        try { Target?.OnContextRestored(nowMs); }
        catch (Exception ex) { Fail(nameof(ContextRestored), ex); }
    }

    private static void Fail(string entry, Exception ex)
    {
        Failures?.Log(entry, ex);
    }
}
