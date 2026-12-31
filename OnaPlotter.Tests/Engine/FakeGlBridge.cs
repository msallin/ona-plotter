using System.Globalization;
using System.Runtime.InteropServices;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="IGlBridge"/> that records every call in order (as a short
/// name in <see cref="Log"/>) and keeps the renderer-side state a test
/// asserts on: batches by handle, the draw order, sources, requested,
/// cancelled and freed tile ids, the wake timer, the camera. It answers
/// what the renderer answers (a viewport size, atlas rects, colours) and
/// drives the engine the way the renderer does (<see cref="Frame"/>,
/// <see cref="FireWake"/>, <see cref="Pointer"/>, <see cref="LoadAll"/>,
/// context events).
/// <para>As the renderer, it runs a frame only when one was asked for:
/// <see cref="Frame"/> throws when the engine requested none, so a test
/// cannot paper over a missing <c>RequestFrame</c>; <see cref="StrayFrame"/>
/// is the explicit exception (a frame the engine did not ask for, to show
/// it does nothing). The wake timer fires only when armed
/// (<see cref="FireWake"/>), at the time it was armed for.</para>
/// </summary>
internal sealed class FakeGlBridge : IGlBridge
{
    internal sealed record Batch(BatchKind Kind, SceneSlot Slot, int Group, WorldPoint Origin, float[] Records);

    /// <summary>A created texture as the renderer holds it: its size,
    /// format and filter, its bytes (every one 0 at creation) and the row
    /// uploads it took.</summary>
    internal sealed class Texture(int width, int height, TextureFormat format)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public TextureFormat Format { get; } = format;
        public byte[] Bytes { get; } = new byte[width * height * GpuTexture.BytesPer(format)];
        /// <summary>(first row, row count) per upload.</summary>
        public List<(int First, int Count)> Uploads { get; } = [];
        public int UploadCount { get; set; }
    }

    public List<string> Log { get; } = [];
    /// <summary>The one export target GlExports routes to, shared by the
    /// bridges of one app (null: this bridge is its own).</summary>
    internal sealed class ExportRouter
    {
        public IGlRendererEvents? Target { get; set; }
    }

    public ExportRouter? Router { get; init; }

    private IGlRendererEvents? _events;

    /// <summary>Where the renderer's events go: the shared target when
    /// there is a router (as in GlExports), else this bridge's own.</summary>
    public IGlRendererEvents? Events => Router is { } r ? r.Target : _events;
    public string? MountedIn { get; private set; }
    public double Width { get; set; } = 1024;
    public double Height { get; set; } = 768;
    public double Dpr { get; set; } = 1;
    public double[] Camera { get; } = new double[CameraExport.Length];
    public int CameraSets { get; private set; }
    public Dictionary<int, Batch> Batches { get; } = [];
    public int[] DrawOrder { get; private set; } = [];
    public Dictionary<int, string> Sources { get; } = [];
    public Dictionary<int, TileSourceKind> SourceKinds { get; } = [];
    /// <summary>Requests not yet answered or cancelled: id -> (source, z, x, y).</summary>
    public Dictionary<int, (int Source, int Z, int X, int Y)> Pending { get; } = [];
    /// <summary>Files of data the renderer holds until the engine takes
    /// them, by request id.</summary>
    public Dictionary<int, byte[]> TileFiles { get; } = [];
    /// <summary>The length of the span of every <see cref="TakeTileBytes"/>.</summary>
    public List<int> TileFileSpans { get; } = [];
    public List<int> Cancelled { get; } = [];
    public List<int> Freed { get; } = [];
    public HashSet<int> Textures { get; } = [];
    public double? WakeDelayMs { get; private set; }
    public int FrameRequests { get; private set; }
    public bool FrameRequested { get; private set; }
    public int Draws { get; private set; }
    public string? Tooltip { get; private set; }
    public bool Interactive { get; private set; }
    public string? Attribution { get; private set; }
    public (bool In, bool Out)? ZoomButtons { get; private set; }
    /// <summary>Whole builds of the sprite atlas.</summary>
    public int AtlasBuilds { get; private set; }
    /// <summary>Additions to the sprite atlas's free room.</summary>
    public int AtlasAdditions { get; private set; }
    /// <summary>The specs of the sprites in the atlas, by place.</summary>
    public double[] AtlasSprites { get; private set; } = [];
    /// <summary>The layout of the last build or addition.</summary>
    public double[] AtlasLayout { get; private set; } = [];
    // The top left corner of each entry of AtlasSprites, as texture coordinates.
    private List<(double U, double V)> AtlasPlaces { get; } = [];

    // --- The label atlas, as glAtlas.js / glRenderer.js keep it ---------------------

    /// <summary>What <see cref="MaxAtlasSize"/> answers (the GPU's limit).</summary>
    public int MaxAtlasSizePx { get; set; } = 4096;
    /// <summary>CSS px per character the fake measures a label line at.</summary>
    public double LabelCharPx { get; set; } = 6;

    /// <summary>Texts the renderer measures as nothing (a renderer that is
    /// not live, a text with no glyphs).</summary>
    public Func<string, bool>? MeasuresAsNothing { get; set; }
    /// <summary>Boxes come back with a width and no height.</summary>
    public bool MeasuresNoHeight { get; set; }
    /// <summary>A renderer that is not live: measuring writes no size.</summary>
    public bool MeasureWritesNothing { get; set; }
    /// <summary>What every size is measured as instead.</summary>
    public double? MeasuredSize { get; set; }
    public int MeasureCalls { get; private set; }
    /// <summary>Texts measured, in the order sent.</summary>
    public List<string> MeasuredTexts { get; } = [];
    public int LabelDrawCalls { get; private set; }
    /// <summary>Label texture resets (a new texture, one upload of everything).</summary>
    public int LabelResets { get; private set; }
    /// <summary>Texture uploads of the label atlas: one per reset that drew
    /// anything, one per entry drawn into its own slot.</summary>
    public int LabelUploads { get; private set; }
    /// <summary>Entries rasterised, whole rebuilds included.</summary>
    public int LabelsRasterised { get; private set; }
    /// <summary>The label texture's size; (0, 0) for none.</summary>
    public (int Width, int Height) LabelTexture { get; private set; }
    /// <summary>What the label texture holds: text and look per slot
    /// (x, y, w, h); a reset empties it.</summary>
    public List<(string Text, int Look, int X, int Y, int W, int H)> LabelSlots { get; } = [];
    /// <summary>The texts drawn by the last draw call, in its order.</summary>
    public List<string> LastDrawnTexts { get; } = [];
    /// <summary>The size of the texture of the map's names, an atlas of its own;
    /// (0, 0) for none.</summary>
    public (int Width, int Height) MapNameTexture { get; private set; }
    /// <summary>What that texture holds, as <see cref="LabelSlots"/>.</summary>
    public List<(string Text, int Look, int X, int Y, int W, int H)> MapNameSlots { get; } = [];
    /// <summary>How many entries each draw call into it had.</summary>
    public List<int> MapNameDraws { get; } = [];
    public bool ThrowOnMeasureLabels { get; set; }
    /// <summary>The same for the names of the map alone, by their looks.</summary>
    public bool ThrowOnMeasureMapNames { get; set; }
    public bool ThrowOnDrawMapNames { get; set; }
    public bool ThrowOnDrawLabels { get; set; }
    public Dictionary<string, int> Colors { get; } = [];
    public int ContextRestores { get; private set; }
    public int Reinits { get; private set; }
    /// <summary>Whether the renderer has the lose-context extension.</summary>
    public bool CanLoseContext { get; set; } = true;
    /// <summary>Whether a loss or restore asked for raises the context
    /// event, as the browser does (off: the browser never answers).</summary>
    public bool RaisesContextEvents { get; set; } = true;
    /// <summary>The last tooltip position.</summary>
    public (double X, double Y)? TooltipAt { get; private set; }
    /// <summary>Failure injection: the next calls of these throw.</summary>
    public bool ThrowOnBuildAtlas { get; set; }
    public bool ThrowOnUpload { get; set; }
    public bool ThrowOnRemove { get; set; }
    public bool ThrowOnDrawOrder { get; set; }
    public bool ThrowOnDraw { get; set; }
    public bool ThrowOnSetCamera { get; set; }
    public bool ThrowOnMount { get; set; }
    public bool ThrowOnUnmount { get; set; }
    public bool ThrowOnClearWake { get; set; }
    public bool ThrowOnRestoreContext { get; set; }
    public bool ThrowOnResolveColor { get; set; }
    public bool ThrowOnRequestFrame { get; set; }
    public bool ThrowOnAttribution { get; set; }
    public bool ThrowOnTakeTileBytes { get; set; }

    /// <summary>Runs once an attribution line was taken.</summary>
    public Action? AfterAttribution { get; set; }
    /// <summary>When the armed wake is due, on <see cref="Clock"/>.</summary>
    public double? WakeDueAt { get; private set; }


    public void Connect(IGlRendererEvents events)
    {
        _events = events;
        if (Router is { } r) r.Target = events;
        Log.Add("connect");
    }

    // GlBridge's rule: clear the shared target only while it is still ours.
    public void Disconnect()
    {
        if (Router is { } r && ReferenceEquals(r.Target, _events)) r.Target = null;
        _events = null;
        Log.Add("disconnect");
    }

    public void Mount(string elementId)
    {
        if (ThrowOnMount) throw new InvalidOperationException("no element #" + elementId);
        MountedIn = elementId;
        Log.Add("mount " + elementId);
    }

    public void Unmount()
    {
        MountedIn = null;
        Batches.Clear();
        Log.Add("unmount");
        if (ThrowOnUnmount) throw new InvalidOperationException("unmount failed");
    }

    public void MeasureViewport(Span<double> sizeOut)
    {
        sizeOut[0] = Width;
        sizeOut[1] = Height;
        sizeOut[2] = Dpr;
        Log.Add("measure");
    }

    public void SetCamera(ReadOnlySpan<double> export)
    {
        if (ThrowOnSetCamera) throw new InvalidOperationException("setCamera failed");
        export.CopyTo(Camera);
        CameraSets++;
        Log.Add("camera");
    }

    public void UploadBatch(int handle, BatchKind kind, SceneSlot slot, int coverageGroup, WorldPoint origin, ReadOnlySpan<byte> records)
    {
        if (ThrowOnUpload) throw new InvalidOperationException("upload failed");
        if (IsLost) return;
        Batches[handle] = new Batch(kind, slot, coverageGroup, origin, MemoryMarshal.Cast<byte, float>(records).ToArray());
        Log.Add("upload " + handle.ToString(CultureInfo.InvariantCulture));
    }

    // The host moves only what it uploaded.
    public void MoveBatch(int handle, WorldPoint origin)
    {
        if (ThrowOnUpload) throw new InvalidOperationException("upload failed");
        if (IsLost) return;
        Batches[handle] = Batches[handle] with { Origin = origin };
        Log.Add("move " + handle.ToString(CultureInfo.InvariantCulture));
    }

    public void RemoveBatch(int handle)
    {
        if (ThrowOnRemove) throw new InvalidOperationException("remove failed");
        Batches.Remove(handle);
        Log.Add("remove " + handle.ToString(CultureInfo.InvariantCulture));
    }

    public void SetDrawOrder(ReadOnlySpan<int> handles)
    {
        if (ThrowOnDrawOrder) throw new InvalidOperationException("setDrawOrder failed");
        if (IsLost) return;
        DrawOrder = handles.ToArray();
        ThrowIfAGroupIsSplit();
        Log.Add("order");
    }

    // glDraw.js gives each coverage group one depth slice, and any other
    // batch between two of its batches ends that slice, so a split group
    // would cover itself: every recording test checks it, in any build
    // configuration (the host's own check is a Debug.Assert).
    private void ThrowIfAGroupIsSplit()
    {
        var done = new HashSet<int>();
        int previous = SceneBatch.NoCoverage;
        foreach (int handle in DrawOrder)
        {
            if (!Batches.TryGetValue(handle, out var batch)) continue;
            int group = batch.Group;
            if (group == previous) continue;
            if (previous != SceneBatch.NoCoverage) done.Add(previous);
            if (group != SceneBatch.NoCoverage && done.Contains(group))
                throw new InvalidOperationException("coverage group " + group + " is split in the draw order");
            previous = group;
        }
    }

    public void Draw()
    {
        if (ThrowOnDraw) throw new InvalidOperationException("draw failed");
        Draws++;
        Log.Add("draw");
    }

    public void RequestFrame()
    {
        if (ThrowOnRequestFrame) throw new InvalidOperationException("requestFrame failed");
        FrameRequests++;
        FrameRequested = !IsLost;
        Log.Add("requestFrame");
    }

    public void ArmWake(double delayMs)
    {
        WakeDelayMs = delayMs;
        WakeDueAt = Clock + delayMs;
        Log.Add("armWake " + delayMs.ToString(CultureInfo.InvariantCulture));
    }

    public void ClearWake()
    {
        if (ThrowOnClearWake) throw new InvalidOperationException("clearWake failed");
        WakeDelayMs = null;
        WakeDueAt = null;
        Log.Add("clearWake");
    }

    public void AddSource(int source, string urlTemplate, TileSourceKind kind)
    {
        Sources[source] = urlTemplate;
        SourceKinds[source] = kind;
        Log.Add("addSource " + source.ToString(CultureInfo.InvariantCulture));
    }

    public void RemoveSource(int source)
    {
        Sources.Remove(source);
        Log.Add("removeSource " + source.ToString(CultureInfo.InvariantCulture));
    }

    public void RequestTiles(ReadOnlySpan<int> requests)
    {
        if (IsLost) return;
        for (int i = 0; i < requests.Length; i += TileRequest.Stride)
            Pending[requests[i]] = (requests[i + 1], requests[i + 2], requests[i + 3], requests[i + 4]);
        Log.Add("request");
    }

    public void CancelTiles(ReadOnlySpan<int> ids)
    {
        foreach (int id in ids)
        {
            Pending.Remove(id);
            TileFiles.Remove(id);
            Cancelled.Add(id);
        }
        Log.Add("cancel");
    }

    public void FreeTiles(ReadOnlySpan<int> ids)
    {
        foreach (int id in ids)
        {
            Textures.Remove(id);
            Freed.Add(id);
        }
        Log.Add("free");
    }

    public bool TakeTileBytes(int id, Span<byte> into)
    {
        TileFileSpans.Add(into.Length);
        if (ThrowOnTakeTileBytes) throw new InvalidOperationException("takeTileBytes failed");
        if (!TileFiles.Remove(id, out var file) || into.Length != file.Length) return false;
        file.CopyTo(into);
        return true;
    }

    public int MaxAtlasSize() => MaxAtlasSizePx;

    // --- Created textures and slot colour chains, as glTextures.js / glColorMatrix.js keep them ---

    /// <summary>What <see cref="MaxTextureSize"/> answers (the GPU's limit).</summary>
    public int MaxTextureSizePx { get; set; } = 4096;
    /// <summary>The created textures the renderer holds, by id.</summary>
    public Dictionary<int, Texture> CreatedTextures { get; } = [];
    public List<int> FreedTextures { get; } = [];
    /// <summary>Textures made (creations that answered true).</summary>
    public int TexturesMade { get; private set; }
    /// <summary>Whether the context is lost (between a loss and a restore
    /// this fake raised). As glRenderer.js, it then holds nothing the GPU
    /// held (<see cref="ForgetGpu"/>) and takes nothing for it.</summary>
    public bool IsLost { get; private set; }
    /// <summary>Each slot's colour chain, stage by stage as set; a slot never
    /// set is the identity.</summary>
    public Dictionary<SceneSlot, float[]> SlotMatrices { get; } = [];
    /// <summary>Each set slot's stamp.</summary>
    public Dictionary<SceneSlot, int> SlotStamps { get; } = [];
    /// <summary>Slot colour chains set, every slot counted.</summary>
    public int SlotMatrixSets { get; private set; }

    public int MaxTextureSize() => MaxTextureSizePx;

    /// <summary>R8 textures are refused, as a GPU out of memory for the
    /// large ones refuses them (the small RGBA tables still made).</summary>
    public bool RefuseR8Textures { get; set; }

    /// <summary>The colour tables (one row of texels) are refused, everything
    /// else made.</summary>
    public bool RefuseOneRowTextures { get; set; }

    public bool CreateTexture(int texture, int width, int height, TextureFormat format)
    {
        Log.Add("createTexture " + texture.ToString(CultureInfo.InvariantCulture));
        if (IsLost || width < 1 || height < 1 || width > MaxTextureSizePx || height > MaxTextureSizePx) return false;
        if (RefuseR8Textures && format == TextureFormat.R8) return false;
        if (RefuseOneRowTextures && height == 1) return false;
        CreatedTextures[texture] = new Texture(width, height, format);
        TexturesMade++;
        return true;
    }

    // glTextures.js: rows inside the texture and exactly their bytes, or it throws.
    /// <summary>The next row upload throws (a renderer bug), once.</summary>
    public bool ThrowOnNextTextureRows { get; set; }

    public void UpdateTextureRows(int texture, int firstRow, int rowCount, ReadOnlySpan<byte> pixels)
    {
        if (ThrowOnNextTextureRows)
        {
            ThrowOnNextTextureRows = false;
            throw new InvalidOperationException("updateTextureRows failed");
        }
        if (!CreatedTextures.TryGetValue(texture, out var t)) return;
        int rowBytes = t.Width * GpuTexture.BytesPer(t.Format);
        if (firstRow < 0 || rowCount < 0 || firstRow + rowCount > t.Height)
            throw new InvalidOperationException($"rows {firstRow} + {rowCount} outside texture {texture}");
        if (pixels.Length != rowCount * rowBytes)
            throw new InvalidOperationException($"{pixels.Length} bytes for {rowCount} rows of {rowBytes}");
        pixels.CopyTo(t.Bytes.AsSpan(firstRow * rowBytes));
        t.UploadCount++;
        t.Uploads.Add((firstRow, rowCount));
    }

    public void FreeTexture(int texture)
    {
        CreatedTextures.Remove(texture);
        FreedTextures.Add(texture);
    }

    public void SetSlotColorMatrix(SceneSlot slot, ReadOnlySpan<float> uniforms, int stages, int stamp)
    {
        if (uniforms.Length != SlotColorChains.UniformLength)
            throw new InvalidOperationException($"a slot colour chain's uniforms are {SlotColorChains.UniformLength} floats, not {uniforms.Length}");
        // Back to rows, as the chain was set: its stages, the identity alone when off.
        var chain = new float[Math.Max(stages, 1) * ColorMatrixLayout.Length];
        for (int i = 0; i < chain.Length; i++)
        {
            int stage = i / ColorMatrixLayout.Length, row = i % ColorMatrixLayout.Length / 5, col = i % 5;
            chain[i] = col < 4
                ? uniforms[stage * 16 + col * 4 + row]
                : uniforms[ColorMatrixLayout.MaxStages * 16 + stage * 4 + row];
        }
        SlotMatrices[slot] = chain;
        SlotStamps[slot] = stamp;
        SlotMatrixSets++;
        Log.Add("slotColorMatrix");
    }

    // glAtlas.js measureLabel with a fixed advance per character: the
    // longest line, the lines' heights (the first at least the body's), the
    // padding and border, at the ratio, rounded up.
    public void MeasureLabels(double devicePixelRatio, string fontFamily, ReadOnlySpan<double> looks, string[] texts,
        ReadOnlySpan<double> lookOf, int count, Span<double> sizesOut)
    {
        if (ThrowOnMeasureLabels) throw new InvalidOperationException("measure failed");
        if (ThrowOnMeasureMapNames && lookOf[0] >= LabelLookSet.FirstOfMap) throw new InvalidOperationException("measure names failed");
        MeasureCalls++;
        for (int i = 0; i < count; i++)
        {
            var look = looks.Slice((int)lookOf[i] * LabelLooks.Stride, LabelLooks.Stride);
            string text = texts[i];
            MeasuredTexts.Add(text);
            if (MeasureWritesNothing) continue;
            if (MeasuredSize is { } size)
            {
                sizesOut[2 * i] = sizesOut[2 * i + 1] = size;
                continue;
            }
            if (MeasuresAsNothing?.Invoke(text) == true)
            {
                sizesOut[2 * i] = sizesOut[2 * i + 1] = 0;
                continue;
            }
            int lines = 1, longest = 0, run = 0;
            foreach (char c in text)
            {
                if (c == '\n')
                {
                    lines++;
                    run = 0;
                }
                else longest = Math.Max(longest, ++run);
            }
            double height = Math.Max(look[0], look[2]) * look[4] + (lines - 1) * look[0] * look[4];
            sizesOut[2 * i] = Math.Ceiling((longest * LabelCharPx + 2 * (look[5] + look[7] + look[12])) * devicePixelRatio);
            sizesOut[2 * i + 1] = MeasuresNoHeight ? 0 : Math.Ceiling((height + 2 * (look[6] + look[7] + look[12])) * devicePixelRatio);
        }
        Log.Add("measureLabels");
    }

    public void DrawLabels(int atlas, double devicePixelRatio, string fontFamily, ReadOnlySpan<double> looks, string[] texts,
        ReadOnlySpan<double> placements, int count, int atlasWidth, int atlasHeight, bool reset)
    {
        if (ThrowOnDrawLabels) throw new InvalidOperationException("draw labels failed");
        if (IsLost) return;
        bool names = atlas == QuadRecord.MapNameTexture;
        if (names && ThrowOnDrawMapNames) throw new InvalidOperationException("draw names failed");
        if (!names && atlas != QuadRecord.GlyphTexture) throw new ArgumentOutOfRangeException(nameof(atlas), atlas, "no label atlas");
        var slots = names ? MapNameSlots : LabelSlots;
        if (reset)
        {
            slots.Clear();
            if (names) MapNameTexture = (atlasWidth, atlasHeight);
            else LabelTexture = (atlasWidth, atlasHeight);
        }
        var texture = names ? MapNameTexture : LabelTexture;
        if (!reset && texture.Width == 0) throw new InvalidOperationException("a label drawn into no texture");
        var drawn = new List<string>();
        for (int i = 0; i < count; i++)
        {
            var p = placements.Slice(i * GlyphAtlas.PlacementStride, GlyphAtlas.PlacementStride);
            int x = (int)p[1], y = (int)p[2], w = (int)p[3], h = (int)p[4];
            // glRenderer.js uploads the slot with its padding: it must lie in the texture.
            if (x - GlyphAtlas.PaddingPx < 0 || y - GlyphAtlas.PaddingPx < 0
                || x + w + GlyphAtlas.PaddingPx > texture.Width || y + h + GlyphAtlas.PaddingPx > texture.Height)
                throw new InvalidOperationException($"label '{texts[i]}' at {x},{y} {w}x{h} is outside the {texture} texture");
            // A slot drawn over replaces what was there.
            slots.RemoveAll(s => s.X < x + w + GlyphAtlas.PaddingPx && x < s.X + s.W + GlyphAtlas.PaddingPx
                && s.Y < y + h + GlyphAtlas.PaddingPx && y < s.Y + s.H + GlyphAtlas.PaddingPx);
            slots.Add((texts[i], (int)p[0], x, y, w, h));
            drawn.Add(texts[i]);
        }
        if (names)
        {
            MapNameDraws.Add(count);
            Log.Add(reset ? "drawNames reset" : "drawNames");
            return;
        }
        LabelDrawCalls++;
        if (reset) LabelResets++;
        LabelUploads += reset ? Math.Min(count, 1) : count;
        LabelsRasterised += count;
        LastDrawnTexts.Clear();
        LastDrawnTexts.AddRange(drawn);
        Log.Add(reset ? "drawLabels reset" : "drawLabels");
    }

    public bool BuildSprites(double devicePixelRatio, bool reset, ReadOnlySpan<double> sprites, ReadOnlySpan<double> layout)
    {
        if (ThrowOnBuildAtlas) throw new InvalidOperationException("atlas failed");
        if (IsLost || (!reset && AtlasSprites.Length == 0)) return false;
        if (reset) AtlasBuilds++;
        else AtlasAdditions++;
        if (reset) AtlasPlaces.Clear();
        AtlasSprites = reset ? sprites.ToArray() : [.. AtlasSprites, .. sprites];
        AtlasLayout = layout.ToArray();
        for (int i = 4; i < layout.Length; i += 4)
            AtlasPlaces.Add((layout[i] / layout[0], layout[i + 1] / layout[1]));
        Log.Add("atlas");
        return true;
    }

    /// <summary>The entry of <see cref="AtlasSprites"/> whose top left corner
    /// is at these texture coordinates.</summary>
    public int AtlasEntryAt(float u0, float v0) =>
        AtlasPlaces.FindIndex(p => (float)p.U == u0 && (float)p.V == v0);

    /// <summary>The page is in its light theme.</summary>
    public bool LightTheme { get; set; }

    /// <summary>The page is in its high-contrast theme, which is a light
    /// one.</summary>
    public bool HighContrastTheme { get; set; }

    public bool ThrowOnPageTheme { get; set; }

    /// <summary>The next question alone fails.</summary>
    public bool ThrowOnNextPageTheme { get; set; }

    public ChartThemeKind PageTheme()
    {
        bool once = ThrowOnNextPageTheme;
        ThrowOnNextPageTheme = false;
        if (once || ThrowOnPageTheme) throw new InvalidOperationException("pageTheme failed");
        Log.Add("pageTheme");
        return HighContrastTheme ? ChartThemeKind.HighContrast : LightTheme ? ChartThemeKind.Light : ChartThemeKind.Dark;
    }

    /// <summary>What the canvas was last told, or null.</summary>
    public ChartThemeKind? CanvasTheme { get; private set; }

    public void SetChartTheme(ChartThemeKind kind)
    {
        CanvasTheme = kind;
        Log.Add("chartTheme " + kind);
    }

    /// <summary>Whether the canvas was last told of a chart of images.</summary>
    public bool CanvasRaster { get; private set; }

    public void SetChartRaster(bool raster)
    {
        CanvasRaster = raster;
        Log.Add("chartRaster " + (raster ? "on" : "off"));
    }

    /// <summary>What <see cref="PrefersReducedMotion"/> answers.</summary>
    public bool ReducedMotion { get; set; }

    /// <summary>The system's setting changes, as the renderer reports
    /// it.</summary>
    public void ChangeReducedMotion(bool reduced)
    {
        ReducedMotion = reduced;
        Events!.OnReducedMotion(reduced);
    }

    public bool PrefersReducedMotion()
    {
        Log.Add("prefersReducedMotion");
        return ReducedMotion;
    }

    public int ResolveColor(string cssColor)
    {
        if (ThrowOnResolveColor) throw new InvalidOperationException("resolveColor failed");
        Log.Add("color " + cssColor);
        return Colors.TryGetValue(cssColor, out int c) ? c : new Rgba(10, 20, 30, 255).Packed;
    }

    public void SetTooltip(string? html)
    {
        Tooltip = html;
        Log.Add("tooltip");
    }

    public void PlaceTooltip(double x, double y)
    {
        TooltipAt = (x, y);
        Log.Add("placeTooltip");
    }

    public void SetInteractive(bool interactive)
    {
        Interactive = interactive;
        Log.Add("interactive " + interactive);
    }

    public void SetAttribution(string html)
    {
        if (ThrowOnAttribution) throw new InvalidOperationException("setAttribution failed");
        Attribution = html;
        Log.Add("attribution");
        AfterAttribution?.Invoke();
    }

    public void SetZoomButtons(bool canZoomIn, bool canZoomOut)
    {
        ZoomButtons = (canZoomIn, canZoomOut);
        Log.Add("zoomButtons");
    }

    /// <summary>The browser takes the context away.</summary>
    public bool LoseContext()
    {
        Log.Add("loseContext");
        if (!CanLoseContext) return false;
        if (RaisesContextEvents)
        {
            IsLost = true;
            ForgetGpu();
            Events?.OnContextLost(Clock);
        }
        return true;
    }

    // What glRenderer.js drops with the context; it keeps the tile sources
    // and the slots' colour matrices, which are its own and not the GPU's.
    private void ForgetGpu()
    {
        Batches.Clear();
        DrawOrder = [];
        Textures.Clear();
        CreatedTextures.Clear();
        AtlasSprites = [];
        AtlasPlaces.Clear();
        LabelTexture = MapNameTexture = default;
        LabelSlots.Clear();
        MapNameSlots.Clear();
        Pending.Clear();
        TileFiles.Clear();
        FrameRequested = false;
    }

    public bool RestoreContext()
    {
        ContextRestores++;
        Log.Add("restoreContext");
        if (ThrowOnRestoreContext) throw new InvalidOperationException("restore failed");
        if (!CanLoseContext) return false;
        if (RaisesContextEvents)
        {
            IsLost = false;
            Events?.OnContextRestored(Clock);
        }
        return true;
    }

    public bool Reinit()
    {
        Reinits++;
        Log.Add("reinit");
        return CanLoseContext;
    }

    /// <summary>performance.now() as JS reports it: <see cref="Clock"/>.</summary>
    public double Now() => Clock;

    // --- Driving the engine as the renderer does --------------------------------

    /// <summary>The frame clock, ms.</summary>
    public double Clock { get; set; } = 1000;

    /// <summary>Runs the requested animation frame <paramref name="stepMs"/>
    /// later; throws when the engine asked for none.</summary>
    public void Frame(double stepMs = 16)
    {
        if (!FrameRequested) throw new InvalidOperationException("no frame was requested");
        StrayFrame(stepMs);
    }

    /// <summary>Runs a frame whether or not one was asked for.</summary>
    public void StrayFrame(double stepMs = 16)
    {
        Clock += stepMs;
        FrameRequested = false;
        Events!.OnFrame(Clock);
    }

    /// <summary>Runs the requested frame at the rAF timestamp
    /// <paramref name="timestampMs"/>, leaving <see cref="Clock"/> (the
    /// timers' clock) where it is: a rAF timestamp trails it.</summary>
    public void FrameAt(double timestampMs)
    {
        if (!FrameRequested) throw new InvalidOperationException("no frame was requested");
        FrameRequested = false;
        Events!.OnFrame(timestampMs);
    }

    /// <summary>Runs requested frames and answers every request as loaded
    /// until the engine asks for nothing more (at most
    /// <paramref name="max"/> rounds); returns the frames run. A wake armed
    /// for the stages' due work (<c>GlEngineHost.NextStageWakeMs</c>: a
    /// held-back label pass, an atlas compaction) within a pass interval is
    /// fired at its time: part of coming to rest. Longer waits (the tile
    /// frame's, an overflowing atlas's) are left armed.</summary>
    public int Settle(int max = 50, double stepMs = 16)
    {
        int frames = 0;
        for (int i = 0; i < max; i++)
        {
            if (FrameRequested)
            {
                Frame(stepMs);
                frames++;
            }
            else if (Pending.Count > 0) LoadAll();
            else if (Events is GlEngineHost { WakeDueMs: { } due } host
                && due - Clock <= Math.Max(OnaPlotter.Engine.Map.Labels.LabelPlacer.DefaultMinPassInterval.TotalMilliseconds, AtlasRoomSchedule.MinRoomCompactionIntervalMs)
                && host.NextStageWakeMs(Clock) == due) FireWake();
            else return frames;
        }
        throw new InvalidOperationException("the engine did not come to rest in " + max + " rounds");
    }

    /// <summary>Fires the armed wake timer at its due time, or
    /// <paramref name="earlyMs"/> before it (a timer the browser runs
    /// early); throws when none is armed.</summary>
    public void FireWake(double earlyMs = 0)
    {
        if (WakeDueAt is not { } due) throw new InvalidOperationException("no wake is armed");
        Clock = Math.Max(Clock, due - earlyMs);
        WakeDelayMs = null;
        WakeDueAt = null;
        Events!.OnWake(Clock);
    }

    /// <summary>Fires the armed wake timer until it asks for a frame (one
    /// set for a deadline that has moved away is only set again), as for a
    /// pulse on screen (<see cref="GlEngineHost.RequestPulseFrame"/>), and
    /// runs that frame <paramref name="lateMs"/> later.</summary>
    public void WakeFrame(double lateMs = 0)
    {
        do FireWake();
        while (!FrameRequested);
        Frame(lateMs);
    }

    /// <summary>One pointer record at the current time plus <paramref name="atMs"/>.</summary>
    public void Pointer(PointerEventType type, int id, double x, double y, PointerKind kind = PointerKind.Touch,
        int buttons = 1, double atMs = 0) =>
        Events!.OnPointer((int)type, id, x, y, 0, Clock + atMs, buttons, (int)kind);


    /// <summary>What the server has of a tile of data; an empty file by
    /// default.</summary>
    public Func<(int Source, int Z, int X, int Y), byte[]> TileFile { get; set; } = _ => [];

    /// <summary>Answers every pending request as loaded.</summary>
    public void LoadAll()
    {
        foreach (int id in Pending.Keys.ToArray()) Load(id);
    }

    /// <summary>Answers a pending request as loaded: an image of 256 px, or
    /// <see cref="TileFile"/>.</summary>
    public void Load(int id)
    {
        if (SourceKinds.GetValueOrDefault(Pending[id].Source) == TileSourceKind.Bytes)
        {
            BringBytes(id, TileFile(Pending[id]));
            return;
        }
        Pending.Remove(id);
        Textures.Add(id);
        Events!.OnTileLoaded(id, 256, 256, Clock);
    }

    /// <summary>The file of a pending request of a source of data comes
    /// in.</summary>
    public void BringBytes(int id, byte[] file)
    {
        Pending.Remove(id);
        TileFiles[id] = file;
        Events!.OnTileBytesReady(id, file.Length, Clock);
    }

    /// <summary>Answers a pending request as failed.</summary>
    public void Fail(int id, int status)
    {
        Pending.Remove(id);
        Events!.OnTileFailed(id, status, Clock);
    }

    /// <summary>Answers every pending request as failed with <paramref name="status"/>.</summary>
    public void FailAll(int status)
    {
        foreach (int id in Pending.Keys.ToArray()) Fail(id, status);
    }

    public void ClearLog() => Log.Clear();
}
