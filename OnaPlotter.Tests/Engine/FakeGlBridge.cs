using System.Globalization;
using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Render;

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
/// <para><see cref="RecordLog"/> off keeps the steady-state paths free of
/// test allocations, for the allocation asserts.</para>
/// </summary>
internal sealed class FakeGlBridge : IGlBridge
{
    internal sealed record Batch(BatchKind Kind, SceneSlot Slot, int Group, WorldPoint Origin, float[] Records);

    /// <summary>A created texture as the renderer holds it: its size,
    /// format and filter, its bytes (every one 0 at creation) and the row
    /// uploads it took.</summary>
    internal sealed class Texture(int width, int height, TextureFormat format, TextureFilter filter)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public TextureFormat Format { get; } = format;
        public TextureFilter Filter { get; } = filter;
        public byte[] Bytes { get; } = new byte[width * height * GpuTexture.BytesPer(format)];
        /// <summary>(first row, row count) per upload, with <see cref="RecordLog"/>.</summary>
        public List<(int First, int Count)> Uploads { get; } = [];
        public int UploadCount { get; set; }
    }

    public List<string> Log { get; } = [];
    public bool RecordLog { get; set; } = true;
    /// <summary>The one export target GlExports routes to, shared by the
    /// bridges of one app (null: this bridge is its own).</summary>
    internal sealed class ExportRouter
    {
        public IGlRendererEvents? Target { get; set; }
    }

    public ExportRouter? Router { get; init; }

    private IGlRendererEvents? _events;

    /// <summary>Where the renderer's events go: the shared target when
    /// there is a router (as GlExports.Target), else this bridge's own.</summary>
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
    /// <summary>Requests not yet answered or cancelled: id -> (source, z, x, y).</summary>
    public Dictionary<int, (int Source, int Z, int X, int Y)> Pending { get; } = [];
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
    public int AtlasBuilds { get; private set; }
    public double[] AtlasSprites { get; private set; } = [];
    /// <summary>Device px size the fake gives every sprite.</summary>
    public double AtlasEntryPx { get; set; } = 20;

    // --- The label atlas, as glAtlas.js / glRenderer.js keep it ---------------------

    /// <summary>What <see cref="MaxAtlasSize"/> answers (the GPU's limit).</summary>
    public int MaxAtlasSizePx { get; set; } = 4096;
    /// <summary>CSS px per character the fake measures a label line at.</summary>
    public double LabelCharPx { get; set; } = 6;

    /// <summary>Texts the renderer measures as nothing (a renderer that is
    /// not live, a text with no glyphs).</summary>
    public Func<string, bool>? MeasuresAsNothing { get; set; }
    public int MeasureCalls { get; private set; }
    /// <summary>Texts measured, in the order sent (with <see cref="RecordLog"/>).</summary>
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
    /// (x, y, w, h), with <see cref="RecordLog"/>; a reset empties it.</summary>
    public List<(string Text, int Look, int X, int Y, int W, int H)> LabelSlots { get; } = [];
    /// <summary>The texts drawn by the last draw call, in its order.</summary>
    public List<string> LastDrawnTexts { get; } = [];
    public bool ThrowOnMeasureLabels { get; set; }
    public bool ThrowOnDrawLabels { get; set; }
    public Dictionary<string, int> Colors { get; } = [];
    public int ContextLosses { get; private set; }
    public int ContextRestores { get; private set; }
    public int Reinits { get; private set; }
    /// <summary>Whether the renderer has the lose-context extension.</summary>
    public bool CanLoseContext { get; set; } = true;
    /// <summary>Whether a loss or restore asked for raises the context
    /// event, as the browser does (off: the browser never answers).</summary>
    public bool RaisesContextEvents { get; set; } = true;
    /// <summary>The last tooltip position.</summary>
    public (double X, double Y)? TooltipAt { get; private set; }
    /// <summary>Atlas entries that fit, in the order sent (sprites, then
    /// labels); the rest come back empty, as from a full atlas.</summary>
    public int AtlasCapacity { get; set; } = int.MaxValue;
    /// <summary>Failure injection: the next calls of these throw.</summary>
    public bool ThrowOnBuildAtlas { get; set; }
    public bool ThrowOnUpload { get; set; }
    public bool ThrowOnRemove { get; set; }
    public bool ThrowOnDraw { get; set; }
    public bool ThrowOnMount { get; set; }
    public bool ThrowOnResolveColor { get; set; }
    public bool ThrowOnRequestFrame { get; set; }
    /// <summary>When the armed wake is due, on <see cref="Clock"/>.</summary>
    public double? WakeDueAt { get; private set; }

    private void Record(string entry)
    {
        if (RecordLog) Log.Add(entry);
    }

    public void Connect(IGlRendererEvents events)
    {
        _events = events;
        if (Router is { } r) r.Target = events;
        Record("connect");
    }

    // GlBridge's rule: clear the shared target only while it is still ours.
    public void Disconnect()
    {
        if (Router is { } r && ReferenceEquals(r.Target, _events)) r.Target = null;
        _events = null;
        Record("disconnect");
    }

    public void Mount(string elementId)
    {
        if (ThrowOnMount) throw new InvalidOperationException("no element #" + elementId);
        MountedIn = elementId;
        if (RecordLog) Log.Add("mount " + elementId);
    }

    public void Unmount()
    {
        MountedIn = null;
        Batches.Clear();
        Record("unmount");
    }

    public void MeasureViewport(Span<double> sizeOut)
    {
        sizeOut[0] = Width;
        sizeOut[1] = Height;
        sizeOut[2] = Dpr;
        Record("measure");
    }

    public void SetCamera(ReadOnlySpan<double> export)
    {
        export.CopyTo(Camera);
        CameraSets++;
        Record("camera");
    }

    public void UploadBatch(int handle, BatchKind kind, SceneSlot slot, int coverageGroup, WorldPoint origin, ReadOnlySpan<byte> records)
    {
        if (ThrowOnUpload) throw new InvalidOperationException("upload failed");
        if (RecordLog) Batches[handle] = new Batch(kind, slot, coverageGroup, origin, MemoryMarshal.Cast<byte, float>(records).ToArray());
        if (RecordLog) Log.Add("upload " + handle.ToString(CultureInfo.InvariantCulture));
    }

    public void RemoveBatch(int handle)
    {
        if (ThrowOnRemove) throw new InvalidOperationException("remove failed");
        Batches.Remove(handle);
        if (RecordLog) Log.Add("remove " + handle.ToString(CultureInfo.InvariantCulture));
    }

    public void SetDrawOrder(ReadOnlySpan<int> handles)
    {
        if (RecordLog)
        {
            DrawOrder = handles.ToArray();
            ThrowIfAGroupIsSplit();
        }
        Record("order");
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
        Record("draw");
    }

    public void RequestFrame()
    {
        if (ThrowOnRequestFrame) throw new InvalidOperationException("requestFrame failed");
        FrameRequests++;
        FrameRequested = true;
        Record("requestFrame");
    }

    public void ArmWake(double delayMs)
    {
        WakeDelayMs = delayMs;
        WakeDueAt = Clock + delayMs;
        if (RecordLog) Log.Add("armWake " + delayMs.ToString(CultureInfo.InvariantCulture));
    }

    public void ClearWake()
    {
        WakeDelayMs = null;
        WakeDueAt = null;
        Record("clearWake");
    }

    public void AddSource(int source, string urlTemplate)
    {
        Sources[source] = urlTemplate;
        if (RecordLog) Log.Add("addSource " + source.ToString(CultureInfo.InvariantCulture));
    }

    public void RemoveSource(int source)
    {
        Sources.Remove(source);
        if (RecordLog) Log.Add("removeSource " + source.ToString(CultureInfo.InvariantCulture));
    }

    public void RequestTiles(ReadOnlySpan<int> requests)
    {
        for (int i = 0; i < requests.Length; i += TileRequest.Stride)
            Pending[requests[i]] = (requests[i + 1], requests[i + 2], requests[i + 3], requests[i + 4]);
        Record("request");
    }

    public void CancelTiles(ReadOnlySpan<int> ids)
    {
        foreach (int id in ids)
        {
            Pending.Remove(id);
            if (RecordLog) Cancelled.Add(id);
        }
        Record("cancel");
    }

    public void FreeTiles(ReadOnlySpan<int> ids)
    {
        foreach (int id in ids)
        {
            Textures.Remove(id);
            if (RecordLog) Freed.Add(id);
        }
        Record("free");
    }

    public int MaxAtlasSize() => MaxAtlasSizePx;

    // --- Created textures and slot colour matrices, as glTextures.js / glColorMatrix.js keep them ---

    /// <summary>What <see cref="MaxTextureSize"/> answers (the GPU's limit).</summary>
    public int MaxTextureSizePx { get; set; } = 4096;
    /// <summary>The created textures the renderer holds, by id; a lost
    /// context empties it, as the renderer forgets them.</summary>
    public Dictionary<int, Texture> CreatedTextures { get; } = [];
    public List<int> FreedTextures { get; } = [];
    /// <summary>Textures made (creations that answered true).</summary>
    public int TexturesMade { get; private set; }
    /// <summary>Whether the context is lost (between a loss and a restore
    /// this fake raised): <see cref="CreateTexture"/> makes nothing then.</summary>
    public bool IsLost { get; private set; }
    /// <summary>Each slot's colour matrix; a slot never set is the identity.</summary>
    public Dictionary<SceneSlot, float[]> SlotMatrices { get; } = [];
    /// <summary>Slot colour chains set, every slot counted.</summary>
    public int SlotMatrixSets { get; private set; }

    public int MaxTextureSize() => MaxTextureSizePx;

    /// <summary>R8 textures are refused, as a GPU out of memory for the
    /// large ones refuses them (the small RGBA tables still made).</summary>
    public bool RefuseR8Textures { get; set; }

    public bool CreateTexture(int texture, int width, int height, TextureFormat format, TextureFilter filter)
    {
        if (RecordLog) Log.Add("createTexture " + texture.ToString(CultureInfo.InvariantCulture));
        if (IsLost || width < 1 || height < 1 || width > MaxTextureSizePx || height > MaxTextureSizePx) return false;
        if (RefuseR8Textures && format == TextureFormat.R8) return false;
        CreatedTextures[texture] = new Texture(width, height, format, filter);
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
        if (RecordLog) t.Uploads.Add((firstRow, rowCount));
    }

    public void FreeTexture(int texture)
    {
        CreatedTextures.Remove(texture);
        if (RecordLog) FreedTextures.Add(texture);
    }

    public void SetSlotColorMatrix(SceneSlot slot, ReadOnlySpan<float> matrix)
    {
        if (!ColorMatrixLayout.IsChainLength(matrix.Length))
            throw new InvalidOperationException($"a slot colour chain is 1 to {ColorMatrixLayout.MaxStages} stages of {ColorMatrixLayout.Length} floats, not {matrix.Length} floats");
        SlotMatrices[slot] = matrix.ToArray();
        SlotMatrixSets++;
        Record("slotColorMatrix");
    }

    // glAtlas.js measureLabel with a fixed advance per character: the
    // longest line, the lines' heights (the first at least the body's), the
    // padding and border, at the ratio, rounded up.
    public void MeasureLabels(double devicePixelRatio, string fontFamily, ReadOnlySpan<double> looks, string[] texts,
        ReadOnlySpan<double> lookOf, int count, Span<double> sizesOut)
    {
        if (ThrowOnMeasureLabels) throw new InvalidOperationException("measure failed");
        MeasureCalls++;
        for (int i = 0; i < count; i++)
        {
            var look = looks.Slice((int)lookOf[i] * LabelLooks.Stride, LabelLooks.Stride);
            string text = texts[i];
            if (RecordLog) MeasuredTexts.Add(text);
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
            sizesOut[2 * i] = Math.Ceiling((longest * LabelCharPx + 2 * (look[5] + look[7])) * devicePixelRatio);
            sizesOut[2 * i + 1] = Math.Ceiling((height + 2 * (look[6] + look[7])) * devicePixelRatio);
        }
        Record("measureLabels");
    }

    public void DrawLabels(double devicePixelRatio, string fontFamily, ReadOnlySpan<double> looks, string[] texts,
        ReadOnlySpan<double> placements, int count, int atlasWidth, int atlasHeight, bool reset)
    {
        if (ThrowOnDrawLabels) throw new InvalidOperationException("draw labels failed");
        LabelDrawCalls++;
        if (RecordLog) LastDrawnTexts.Clear();
        if (reset)
        {
            LabelResets++;
            LabelTexture = (atlasWidth, atlasHeight);
            LabelSlots.Clear();
            if (count > 0) LabelUploads++;
        }
        else
        {
            if (LabelTexture.Width == 0) throw new InvalidOperationException("a label drawn into no texture");
            LabelUploads += count;
        }
        LabelsRasterised += count;
        for (int i = 0; i < count; i++)
        {
            var p = placements.Slice(i * GlyphAtlas.PlacementStride, GlyphAtlas.PlacementStride);
            int x = (int)p[1], y = (int)p[2], w = (int)p[3], h = (int)p[4];
            // glRenderer.js uploads the slot with its padding: it must lie in the texture.
            if (x - GlyphAtlas.PaddingPx < 0 || y - GlyphAtlas.PaddingPx < 0
                || x + w + GlyphAtlas.PaddingPx > LabelTexture.Width || y + h + GlyphAtlas.PaddingPx > LabelTexture.Height)
                throw new InvalidOperationException($"label '{texts[i]}' at {x},{y} {w}x{h} is outside the {LabelTexture} texture");
            if (RecordLog) DrawSlot(texts[i], (int)p[0], x, y, w, h);
        }
        Record(reset ? "drawLabels reset" : "drawLabels");
    }

    // A method of its own: a lambda capturing the loop's locals would
    // allocate its closure on every iteration, logging or not.
    private void DrawSlot(string text, int look, int x, int y, int w, int h)
    {
        LastDrawnTexts.Add(text);
        // A slot drawn over replaces what was there.
        LabelSlots.RemoveAll(s => s.X < x + w + GlyphAtlas.PaddingPx && x < s.X + s.W + GlyphAtlas.PaddingPx
            && s.Y < y + h + GlyphAtlas.PaddingPx && y < s.Y + s.H + GlyphAtlas.PaddingPx);
        LabelSlots.Add((text, look, x, y, w, h));
    }

    public void BuildSprites(double devicePixelRatio, ReadOnlySpan<double> sprites, Span<double> rectsOut)
    {
        if (ThrowOnBuildAtlas) throw new InvalidOperationException("atlas failed");
        AtlasBuilds++;
        AtlasSprites = sprites.ToArray();
        int entries = sprites.Length / SpriteSpec.Stride;
        rectsOut[0] = 1024;
        rectsOut[1] = 1024;
        for (int i = 0; i < Math.Min(entries, AtlasCapacity); i++)
        {
            rectsOut[2 + i * 4] = (i % 32) * 32;
            rectsOut[3 + i * 4] = (i / 32) * 32;
            rectsOut[4 + i * 4] = AtlasEntryPx;
            rectsOut[5 + i * 4] = AtlasEntryPx;
        }
        Record("atlas");
    }

    /// <summary>What <see cref="IsLightTheme"/> answers.</summary>
    public bool LightTheme { get; set; }

    public bool IsLightTheme()
    {
        Record("isLightTheme");
        return LightTheme;
    }

    /// <summary>What <see cref="PrefersReducedMotion"/> answers.</summary>
    public bool ReducedMotion { get; set; }

    public bool PrefersReducedMotion()
    {
        Record("prefersReducedMotion");
        return ReducedMotion;
    }

    public int ResolveColor(string cssColor)
    {
        if (ThrowOnResolveColor) throw new InvalidOperationException("resolveColor failed");
        if (RecordLog) Log.Add("color " + cssColor);
        return Colors.TryGetValue(cssColor, out int c) ? c : new Rgba(10, 20, 30, 255).Packed;
    }

    public void SetTooltip(string? html)
    {
        Tooltip = html;
        Record("tooltip");
    }

    public void PlaceTooltip(double x, double y)
    {
        TooltipAt = (x, y);
        Record("placeTooltip");
    }

    public void SetInteractive(bool interactive)
    {
        Interactive = interactive;
        if (RecordLog) Log.Add("interactive " + interactive);
    }

    public void SetAttribution(string html)
    {
        Attribution = html;
        Record("attribution");
    }

    public void SetZoomButtons(bool canZoomIn, bool canZoomOut)
    {
        ZoomButtons = (canZoomIn, canZoomOut);
        Record("zoomButtons");
    }

    public bool LoseContext()
    {
        ContextLosses++;
        Record("loseContext");
        if (!CanLoseContext) return false;
        if (RaisesContextEvents)
        {
            // glRenderer.js forgets every created texture with the context.
            IsLost = true;
            CreatedTextures.Clear();
            Events?.OnContextLost(Clock);
        }
        return true;
    }

    public bool RestoreContext()
    {
        ContextRestores++;
        Record("restoreContext");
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
        Record("reinit");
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
            else if (WakeDueAt is { } due
                && due - Clock <= Math.Max(OnaPlotter.Engine.Map.LabelPlacer.DefaultMinPassInterval.TotalMilliseconds, AtlasRoomSchedule.MinRoomCompactionIntervalMs)
                && Events is GlEngineHost host && host.NextStageWakeMs(Clock) == due) FireWake();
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

    /// <summary>One pointer record at the current time plus <paramref name="atMs"/>.</summary>
    public void Pointer(PointerEventType type, int id, double x, double y, PointerKind kind = PointerKind.Touch,
        int buttons = 1, double atMs = 0) =>
        Events!.OnPointer((int)type, id, x, y, 0, 0, Clock + atMs, buttons, (int)kind);

    // Reused so answering requests allocates nothing (allocation asserts).
    private int[] _answer = new int[256];

    private int SnapshotPending()
    {
        if (_answer.Length < Pending.Count) _answer = new int[Pending.Count * 2];
        int n = 0;
        foreach (var id in Pending.Keys) _answer[n++] = id;
        return n;
    }

    /// <summary>Answers every pending request as loaded (256 px).</summary>
    public void LoadAll()
    {
        int n = SnapshotPending();
        for (int i = 0; i < n; i++)
        {
            int id = _answer[i];
            Pending.Remove(id);
            Textures.Add(id);
            Events!.OnTileLoaded(id, 256, 256, Clock);
        }
    }

    /// <summary>Answers every pending request as failed with <paramref name="status"/>.</summary>
    public void FailAll(int status)
    {
        int n = SnapshotPending();
        for (int i = 0; i < n; i++)
        {
            int id = _answer[i];
            Pending.Remove(id);
            Events!.OnTileFailed(id, status, Clock);
        }
    }

    public void ClearLog() => Log.Clear();
}
