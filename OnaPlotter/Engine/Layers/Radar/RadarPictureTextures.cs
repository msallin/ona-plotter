using OnaPlotter.Engine.Radar;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Radar;

/// <summary>
/// What one radar picture puts on the GPU: its cell textures
/// (<see cref="RadarTextureSplit"/>), its colour table and its spokes' origins
/// (<see cref="RadarSpokeOrigins"/>). Each frame its owner has them made
/// (<see cref="EnsureMade"/>) and, while the picture is in view, their content
/// brought up to date (<see cref="Send"/>).
/// <list type="bullet">
/// <item><b>No room.</b> A texture the GPU does not make outside a context
/// loss, or a picture beyond its limit, is <see cref="Undrawable"/>. A refusal
/// counts from the second frame in a row, so the frame between a context
/// going and its loss reaching C# does not read as no room.</item>
/// <item><b>A context loss</b> takes the textures. They are made again when
/// the context is back, split anew when its texture limit asks for another
/// split, and sent whole.</item>
/// </list>
/// Sending allocates nothing.
/// </summary>
internal sealed class RadarPictureTextures : IDisposable
{
    private readonly GlEngineHost _host;
    private readonly string _radarId;
    private readonly RadarPolarImage _image;
    private readonly Action _splitChanging;
    private readonly ILogger _logger;
    private readonly int[] _partIds = new int[RadarRecord.MaxParts];
    private readonly byte[] _lutBytes = new byte[RadarPalette.Size * 4];
    private GpuTexture[] _parts = [];
    private RadarTextureSplit _split;
    // This context's texture limit cannot hold the picture.
    private bool _doesNotFit;
    // Frames in a row whose textures the GPU did not make.
    private int _refusedFrames;
    private int _lutVersion = -1;
    private int _originsVersion = -1;
    private bool _sendWhole;
    private LogGate _textureLog = LogGate.UntilRecovered();
    private LogGate _fitLog = LogGate.UntilRecovered();

    /// <param name="splitChanging">Called before the textures are replaced by
    /// those of another split: a record on the chart names the old ones.</param>
    public RadarPictureTextures(GlEngineHost host, string radarId, RadarPolarImage image, Action splitChanging, ILogger logger)
    {
        _host = host;
        _radarId = radarId;
        _image = image;
        _splitChanging = splitChanging;
        _logger = logger;
        host.Health.ContextRestored += OnContextRestored;
    }

    /// <summary>The GPU has no room for the picture (NoGpu).</summary>
    public bool Undrawable { get; private set; }

    /// <summary>The colour table, null until it was first made.</summary>
    public GpuTexture? Lut { get; private set; }

    /// <summary>The spokes' origins, null until they were first made.</summary>
    public GpuTexture? Origins { get; private set; }

    /// <summary>The cell textures, in row order.</summary>
    public ReadOnlySpan<GpuTexture> Parts => _parts;

    /// <summary>The ids of <see cref="Parts"/>.</summary>
    public ReadOnlySpan<int> PartIds => _partIds.AsSpan(0, _parts.Length);

    public int RowsPerPart => _split.RowsPerPart;

    /// <summary>Whether a picture fits a GPU of <paramref name="maxTextureSize"/>
    /// px textures, and how its rows split.</summary>
    public static bool Fits(RadarPolarImage image, int maxTextureSize, out RadarTextureSplit split)
        => RadarTextureSplit.TryFor(image.Spokes, maxTextureSize, out split) && image.CellsPerSpoke <= maxTextureSize;

    /// <summary>Makes what the GPU does not hold; false while a texture is not
    /// held, and nothing of the picture can be drawn.</summary>
    public bool EnsureMade()
    {
        // While the GPU holds them all its limit stands: only a context loss
        // changes it, and that takes them.
        if (Lut is not null && AllResident()) return true;
        if (!EnsureSplit()) return false;
        if (Lut!.EnsureCreated()) _sendWhole = true;
        if (Origins!.EnsureCreated()) _sendWhole = true;
        foreach (var part in _parts)
            if (part.EnsureCreated()) _sendWhole = true;
        if (!AllResident())
        {
            NotMade();
            return false;
        }
        _refusedFrames = 0;
        Undrawable = false;
        _textureLog.Recover();
        return true;
    }

    /// <summary>Uploads what changed since the last call and has the chart
    /// drawn again for it. Until the next one nothing is lost: the image keeps
    /// its dirty rows, the table and the origins their versions. Only after
    /// <see cref="EnsureMade"/> was true in this frame.</summary>
    public void Send()
    {
        bool sent = SendLut() | SendOrigins();
        try
        {
            sent |= SendCells();
        }
        catch
        {
            // Rows taken but not uploaded go whole next time.
            _sendWhole = true;
            throw;
        }
        // New texture content under a record that may not change.
        if (sent) _host.Redraw();
    }

    // The textures' objects for this GPU's limit, on first use (after the
    // mount, so the limit is known); false while the limit is not known or
    // the picture does not fit it.
    private bool EnsureSplit()
    {
        if (_doesNotFit) return false;
        int max = _host.Bridge.MaxTextureSize();
        if (max < 1) return false;
        if (!Fits(_image, max, out var split))
        {
            Free();
            Undrawable = true;
            _doesNotFit = true;
            if (_fitLog.ShouldLog())
                _logger.LogError("Radar {RadarId}: {Spokes} spokes of {Cells} cells do not fit this GPU's {Max} px textures",
                    _radarId, _image.Spokes, _image.CellsPerSpoke, max);
            return false;
        }
        _fitLog.Recover();
        if (Lut is not null && split == _split) return true;
        _splitChanging();
        Free();
        _split = split;
        _parts = new GpuTexture[split.Parts];
        for (int k = 0; k < split.Parts; k++)
        {
            _parts[k] = new GpuTexture(_host.Bridge, _host.Health, _image.CellsPerSpoke, split.RowsIn(k), TextureFormat.R8);
            _partIds[k] = _parts[k].Id;
        }
        Lut = new GpuTexture(_host.Bridge, _host.Health, RadarPalette.Size, 1, TextureFormat.Rgba8);
        Origins = new GpuTexture(_host.Bridge, _host.Health, RadarSpokeOrigins.TextureWidth,
            _image.Origins.TextureHeight, TextureFormat.Rgba8);
        return true;
    }

    // The colour table, premultiplied, when it is new or the palette changed.
    private bool SendLut()
    {
        var palette = _image.Palette;
        if (!_sendWhole && palette.Version == _lutVersion) return false;
        ReadOnlySpan<uint> rgba = palette.Rgba;
        for (int i = 0; i < RadarPalette.Size; i++)
        {
            uint w = rgba[i];
            uint a = w >> 24;
            _lutBytes[i * 4] = Premultiply(w & 0xFF, a);
            _lutBytes[i * 4 + 1] = Premultiply((w >> 8) & 0xFF, a);
            _lutBytes[i * 4 + 2] = Premultiply((w >> 16) & 0xFF, a);
            _lutBytes[i * 4 + 3] = (byte)a;
        }
        Lut!.UpdateRows(0, 1, _lutBytes);
        _lutVersion = palette.Version;
        return true;
    }

    private static byte Premultiply(uint c, uint a) => (byte)((c * a + 127) / 255);

    // Where the spokes were sent from, when the boat or a spoke moved one.
    private bool SendOrigins()
    {
        var origins = _image.Origins;
        if (!_sendWhole && origins.Version == _originsVersion) return false;
        Origins!.UpdateRows(0, origins.TextureHeight, origins.Texels);
        _originsVersion = origins.Version;
        return true;
    }

    // Every row (textures made now, or rows taken but lost), else the dirty
    // runs, each into its part or parts straight from the picture's memory.
    private bool SendCells()
    {
        if (_sendWhole)
        {
            while (_image.TryTakeDirtyRun(out _, out _)) { }
            for (int k = 0; k < _parts.Length; k++)
            {
                int rows = _split.RowsIn(k);
                _parts[k].UpdateRows(0, rows, _image.RowRun(_split.FirstRow(k), rows));
            }
            _sendWhole = false;
            return true;
        }
        bool sent = false;
        while (_image.TryTakeDirtyRun(out int firstRow, out int rowCount))
        {
            int end = firstRow + rowCount;
            while (firstRow < end)
            {
                int k = firstRow / _split.RowsPerPart;
                int first = _split.FirstRow(k);
                int count = Math.Min(end, first + _split.RowsIn(k)) - firstRow;
                _parts[k].UpdateRows(firstRow - first, count, _image.RowRun(firstRow, count));
                sent = true;
                firstRow += count;
            }
        }
        return sent;
    }

    private bool AllResident()
    {
        if (!Lut!.IsResident || !Origins!.IsResident) return false;
        foreach (var part in _parts)
            if (!part.IsResident) return false;
        return true;
    }

    // A texture the GPU did not make outside a context loss, in two frames in
    // a row (the renderer refuses textures as soon as its context goes, a
    // moment before the loss reaches C#): the picture is not drawable
    // until it is made. Each frame tries again (the spoke frames ask for
    // them), so it never spins the frame loop by itself.
    private void NotMade()
    {
        if (_host.IsContextLost)
        {
            _refusedFrames = 0;
            return;
        }
        if (++_refusedFrames < 2)
        {
            _host.RequestFrame();
            return;
        }
        Undrawable = true;
        if (_textureLog.ShouldLog())
            _logger.LogWarning("Radar {RadarId}: the GPU did not make the radar picture's textures; the chart shows no radar picture (NO OVERLAY) until it does",
                _radarId);
    }

    // The restored context may have another texture limit.
    private void OnContextRestored() => _doesNotFit = false;

    private void Free()
    {
        Lut?.Dispose();
        Lut = null;
        Origins?.Dispose();
        Origins = null;
        foreach (var part in _parts) part.Dispose();
        _parts = [];
        Array.Clear(_partIds);
    }

    public void Dispose()
    {
        _host.Health.ContextRestored -= OnContextRestored;
        Free();
    }
}
