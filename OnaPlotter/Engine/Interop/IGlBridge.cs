using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Interop;

/// <summary>
/// The calls the engine makes on its WebGL2 renderer (<c>wwwroot/js/gl/</c>).
/// <c>GlBridge</c> implements it with <c>[JSImport]</c> in the browser;
/// tests use a recording fake. Every call is synchronous and every span is
/// read during the call only (it crosses as a <c>MemoryView</c> over WASM
/// memory, no copy).
///
/// <para><b>Per frame</b> at most <see cref="SetCamera"/>, the uploads of
/// changed batches, <see cref="Draw"/> and the wake timer cross; an
/// unchanged frame crosses nothing but what the host decides to draw.</para>
/// </summary>
public interface IGlBridge
{
    /// <summary>Routes the renderer's events (<c>[JSExport]</c>) to
    /// <paramref name="events"/> until <see cref="Disconnect"/>.</summary>
    void Connect(IGlRendererEvents events);

    void Disconnect();

    /// <summary>Puts this bridge's renderer (its canvas and context made
    /// when the bridge was created) into the element and starts input
    /// capture.</summary>
    void Mount(string elementId);

    /// <summary>Takes the canvas out, stops input and frees every GPU
    /// resource; the renderer is gone for good (a new map creates a new
    /// bridge). A renderer that is no longer the live one is left alone.
    /// Idempotent, and safe before or after a failed <see cref="Mount"/>.</summary>
    void Unmount();

    /// <summary>The renderer's clock (<c>performance.now()</c>): the time
    /// to hand the engine for a call that is not a reply, and the base of
    /// the wake timer's delay.</summary>
    double Now();

    /// <summary>Writes the canvas's current CSS width, height and the
    /// device pixel ratio into <paramref name="sizeOut"/> (3 doubles).</summary>
    void MeasureViewport(Span<double> sizeOut);

    /// <summary>The <see cref="CameraExport"/>; the renderer builds every
    /// batch's matrix from it in float64.</summary>
    void SetCamera(ReadOnlySpan<double> export);

    /// <summary>Creates or replaces batch <paramref name="handle"/>: its
    /// records (layout per <paramref name="kind"/>, see
    /// <see cref="Render.QuadRecord"/>), the slot it draws in (for the
    /// slot's colour chain, <see cref="SetSlotColorMatrix"/>), the origin
    /// its records are relative to, and the single-coverage group it draws
    /// in (-1 for none; consecutive batches of one group share it).</summary>
    void UploadBatch(int handle, BatchKind kind, SceneSlot slot, int coverageGroup, WorldPoint origin, ReadOnlySpan<byte> records);

    /// <summary>Gives batch <paramref name="handle"/> another origin; its
    /// records stay as uploaded. A handle the GPU does not hold is a
    /// no-op.</summary>
    void MoveBatch(int handle, WorldPoint origin);

    void RemoveBatch(int handle);

    /// <summary>The handles to draw, bottom to top.</summary>
    void SetDrawOrder(ReadOnlySpan<int> handles);

    void Draw();

    /// <summary>Schedules one animation frame (idempotent until it runs).</summary>
    void RequestFrame();

    /// <summary>Arms the one wake timer: a frame is requested after
    /// <paramref name="delayMs"/>. Re-arming replaces the previous timer.</summary>
    void ArmWake(double delayMs);

    void ClearWake();

    /// <summary>A tile source and what its tiles are: images it uploads
    /// (<see cref="IGlRendererEvents.OnTileLoaded"/>) or data it hands over
    /// (<see cref="IGlRendererEvents.OnTileBytesReady"/>).</summary>
    void AddSource(int source, string urlTemplate, Tiles.TileSourceKind kind);

    void RemoveSource(int source);

    /// <summary><see cref="TileRequest"/> records.</summary>
    void RequestTiles(ReadOnlySpan<int> requests);

    void CancelTiles(ReadOnlySpan<int> ids);

    void FreeTiles(ReadOnlySpan<int> ids);

    /// <summary>Copies the file of tile <paramref name="id"/>
    /// (<see cref="IGlRendererEvents.OnTileBytesReady"/>) into
    /// <paramref name="into"/>, which has exactly its length, and lets the
    /// renderer's go. With a span of another length the file goes too, but
    /// nothing is copied. False when nothing was, also for a tile it does not
    /// hold.</summary>
    bool TakeTileBytes(int id, Span<byte> into);

    /// <summary>Rasterises the sprites (<see cref="Render.SpriteSpec.Stride"/>
    /// doubles each) into the sprite atlas texture, each at its rect in
    /// <paramref name="layout"/>: <c>[sheetW, sheetH, drawnW, drawnH, then
    /// x, y, w, h per sprite]</c> in device px, an empty rect for one that is
    /// not drawn. <paramref name="reset"/>: into a new texture of the sheet's
    /// size, <c>drawnW</c> x <c>drawnH</c> of it drawn. Otherwise into the
    /// free room of the one there. False, and nothing drawn, when there is no
    /// texture to draw into (or no context).</summary>
    bool BuildSprites(double devicePixelRatio, bool reset, ReadOnlySpan<double> sprites, ReadOnlySpan<double> layout);

    /// <summary>The largest side an atlas texture may have: 4096,
    /// or the GPU's <c>MAX_TEXTURE_SIZE</c> when that is smaller.</summary>
    int MaxAtlasSize();

    /// <summary>Measures the first <paramref name="count"/> of
    /// <paramref name="texts"/>, text <c>i</c> drawn in look
    /// <c>lookOf[i]</c> of the <paramref name="looks"/> table
    /// (<see cref="Render.LabelLooks.Stride"/> doubles per
    /// <see cref="Map.Labels.LabelLook"/>) in <paramref name="fontFamily"/>
    /// at the ratio, and writes the box of each, padding and border
    /// included, as <c>[w, h]</c> in whole device px into
    /// <paramref name="sizesOut"/>.</summary>
    void MeasureLabels(double devicePixelRatio, string fontFamily, ReadOnlySpan<double> looks, string[] texts,
        ReadOnlySpan<double> lookOf, int count, Span<double> sizesOut);

    /// <summary>
    /// Rasterises the first <paramref name="count"/> of <paramref name="texts"/>
    /// into a label atlas texture, text <c>i</c> at
    /// <c>placements[i * 5 ..]</c> = <c>[look, x, y, w, h]</c> in device px
    /// (the box <see cref="MeasureLabels"/> gave, inside a slot with
    /// <see cref="Render.GlyphAtlas.PaddingPx"/> of clear space around it).
    /// <para>With <paramref name="reset"/> the texture is made anew at
    /// <paramref name="atlasWidth"/> x <paramref name="atlasHeight"/>, clear
    /// (0 x 0 frees it), and every entry is drawn into one canvas uploaded
    /// once; without, each entry is drawn and uploaded into its own slot,
    /// and nothing else in the texture changes. Either way the canvas memory
    /// is let go before the call returns.</para>
    /// </summary>
    /// <param name="atlas"><see cref="Render.QuadRecord.GlyphTexture"/> or
    /// <see cref="Render.QuadRecord.MapNameTexture"/>.</param>
    void DrawLabels(int atlas, double devicePixelRatio, string fontFamily, ReadOnlySpan<double> looks, string[] texts,
        ReadOnlySpan<double> placements, int count, int atlasWidth, int atlasHeight, bool reset);

    /// <summary>The largest side any texture may have: the GPU's
    /// <c>MAX_TEXTURE_SIZE</c> (at least 2048 in WebGL2; 4096 on some
    /// tablets). Read again at a context restore, constant between.</summary>
    int MaxTextureSize();

    /// <summary>
    /// Makes texture <paramref name="texture"/> (an id the engine chose,
    /// <see cref="Render.GpuTexture.Id"/>; one it holds already is replaced),
    /// <paramref name="width"/> x <paramref name="height"/> texels of
    /// <paramref name="format"/>, every byte 0, sampled at
    /// the nearest texel and clamped at the edges. False, with
    /// nothing made, while the context is lost or for a side outside 1 ..
    /// <see cref="MaxTextureSize"/>. A lost context takes every texture with
    /// it; its owner makes it again after the restore
    /// (<see cref="Render.GpuTexture"/>).
    /// </summary>
    bool CreateTexture(int texture, int width, int height, Render.TextureFormat format);

    /// <summary>Replaces rows <paramref name="firstRow"/> ..
    /// <paramref name="firstRow"/> + <paramref name="rowCount"/> - 1 of a
    /// texture with <paramref name="pixels"/>: tightly packed rows of width
    /// x bytes per texel, uploaded as given (no premultiplication). A texture
    /// the renderer does not hold (freed, or gone with the context) is a
    /// no-op.</summary>
    void UpdateTextureRows(int texture, int firstRow, int rowCount, ReadOnlySpan<byte> pixels);

    /// <summary>Frees a texture; one the renderer does not hold is a no-op.</summary>
    void FreeTexture(int texture);

    /// <summary>The colour chain of every batch in <paramref name="slot"/>, as
    /// <see cref="Render.SlotColorChains"/> lays it out: the uniforms
    /// (<see cref="Render.SlotColorChains.UniformLength"/> floats), how many
    /// stages the shader runs (0 turns it off; every slot starts so), and the
    /// stamp that names the values: a program holding it needs no upload. It
    /// is the renderer's state, not the GPU's, so it survives a context loss:
    /// send it once per change. Owners call
    /// <see cref="GlEngineHost.SetSlotColorMatrix"/>, which also redraws.</summary>
    void SetSlotColorMatrix(SceneSlot slot, ReadOnlySpan<float> uniforms, int stages, int stamp);

    /// <summary>The theme of the page: dark, light or high contrast, never
    /// night (<c>theme-effective-light</c> and <c>theme-high-contrast</c> on
    /// the document).</summary>
    ChartThemeKind PageTheme();

    /// <summary>Makes the canvas take the colour tokens of a look
    /// (<c>data-chart-theme</c>), which <see cref="ResolveColor"/> and the
    /// background are read from.</summary>
    void SetChartTheme(ChartThemeKind kind);

    /// <summary>Marks the canvas as holding a chart of images, or not, which
    /// some tokens of a theme go by. Takes effect on <see cref="ResolveColor"/>
    /// at once.</summary>
    void SetChartRaster(bool raster);

    /// <summary>Whether the helm asked the system for less motion
    /// (<c>prefers-reduced-motion: reduce</c>), read at the mount; a change
    /// comes as <see cref="IGlRendererEvents.OnReducedMotion"/>.</summary>
    bool PrefersReducedMotion();

    /// <summary>A CSS colour (plain, or <c>var(--token, fallback)</c>
    /// resolved against the live theme) as a <see cref="Render.Rgba"/> word.</summary>
    int ResolveColor(string cssColor);

    /// <summary>Shows <paramref name="html"/> as the map's tooltip, or hides
    /// it (null).</summary>
    void SetTooltip(string? html);

    /// <summary>Places the tooltip above a point (CSS px in the map).</summary>
    void PlaceTooltip(double x, double y);

    /// <summary>Whether the pointer is over something clickable (cursor).</summary>
    void SetInteractive(bool interactive);

    /// <summary>The attribution line (trusted HTML from C#).</summary>
    void SetAttribution(string html);

    /// <summary>Shows the zoom buttons, enabled per direction.</summary>
    void SetZoomButtons(bool canZoomIn, bool canZoomOut);

    /// <summary>Asks for a lost GPU context back
    /// (<c>WEBGL_lose_context</c>). False when the browser has no such
    /// extension and nothing happens.</summary>
    bool RestoreContext();

    /// <summary>Drops the context and restores it after the loss event
    /// (browsers refuse a restore during that event): the engine's reset.
    /// False when it cannot.</summary>
    bool Reinit();
}

/// <summary>
/// What the renderer tells the engine (<c>[JSExport]</c> in the browser).
/// Every time is JS's <c>performance.now()</c>.
/// </summary>
public interface IGlRendererEvents
{
    /// <summary>The animation frame the engine asked for.</summary>
    void OnFrame(double nowMs);

    /// <summary>The wake timer fired.</summary>
    void OnWake(double nowMs);

    /// <summary>The browser's <c>online</c> event.</summary>
    void OnNetworkOnline(double nowMs);

    /// <summary>The renderer could not rebuild itself (a restore failed).</summary>
    void OnRendererFailed(double nowMs);

    /// <summary>The test handle's <c>__onaMap.setCamera</c>: one
    /// gesture step to this view, without the end-of-move work. It stops a
    /// running move and turn, and its bearing stays until the orientation's
    /// angle next changes.</summary>
    void OnCameraStep(double lat, double lon, double zoom, double bearingDeg);

    /// <summary>The end of a run of <see cref="OnCameraStep"/> calls
    /// (<c>__onaMap.endCamera</c>): the camera settles once.</summary>
    void OnCameraEnd();

    /// <summary>The test handle's <c>__onaMap.panBy</c>: the view moves
    /// (<paramref name="dx"/>, <paramref name="dy"/>) CSS px in screen axes
    /// from the engine's camera (the point drawn there comes to the
    /// centre), as a program's pan, and settles.</summary>
    void OnCameraPanBy(double dx, double dy);

    /// <summary>The test handle's <c>__onaMap.setView</c>: the view centres
    /// on (<paramref name="lat"/>, <paramref name="lon"/>) at
    /// <paramref name="zoom"/>, keeping the engine's bearing, and
    /// settles.</summary>
    void OnCameraJump(double lat, double lon, double zoom);

    /// <summary>One DOM pointer or wheel event, the nine
    /// <see cref="PointerBatch"/> fields. The engine batches them and feeds
    /// the batch to the gestures at the next frame, before the tick.</summary>
    void OnPointer(double type, double pointerId, double x, double y, double dx, double dy,
        double timeMs, double buttons, double kind);

    /// <summary>The mouse left the canvas (hover ends).</summary>
    void OnPointerLeave(double nowMs);

    /// <summary>Window blur or the page hidden: every pointer is gone.</summary>
    void OnCancelInput(double nowMs);

    /// <summary>The canvas's CSS size or the device pixel ratio changed.</summary>
    void OnResize(double width, double height, double devicePixelRatio);

    /// <summary>The system's reduced-motion setting changed.</summary>
    void OnReducedMotion(bool reduced);

    /// <summary>A zoom button: +1 in, -1 out.</summary>
    void OnZoomButton(double direction);

    /// <summary>A tile was uploaded, as a layer of the texture page
    /// <paramref name="page"/> of <paramref name="pageLayers"/> layers
    /// (what <see cref="Tiles.TileCache"/> counts).</summary>
    void OnTileLoaded(int id, int widthPx, int heightPx, int page, int pageLayers, double nowMs);

    /// <summary>A tile did not load: the HTTP status, 0 for a network
    /// failure, or <see cref="Tiles.TileReply.Unusable"/> for an image that does not
    /// decode or data over <see cref="Vector.DecodeLimits.MaxBytes"/>.</summary>
    void OnTileFailed(int id, int httpStatus, double nowMs);

    /// <summary>The file of a <see cref="Tiles.TileSourceKind.Bytes"/>
    /// source's tile is here, <paramref name="length"/> bytes of it. The
    /// renderer holds it until <see cref="IGlBridge.TakeTileBytes"/>, or until
    /// the tile is cancelled or the context lost.</summary>
    void OnTileBytesReady(int id, int length, double nowMs);

    void OnContextLost(double nowMs);

    void OnContextRestored(double nowMs);
}
