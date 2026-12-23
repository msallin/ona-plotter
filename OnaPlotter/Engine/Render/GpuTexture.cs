using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Engine.Render;

/// <summary>Texel layout of a <see cref="GpuTexture"/>; <c>glTextures.js</c>
/// mirrors the values.</summary>
public enum TextureFormat
{
    /// <summary>Four bytes per texel, R G B A, premultiplied alpha (what
    /// the renderer composites): an external picture, a colour table.</summary>
    Rgba8 = 0,
    /// <summary>One byte per texel, read as the red channel: an index or a
    /// level a shader looks up (radar cells through their palette).</summary>
    R8 = 1,
}

/// <summary>How a <see cref="GpuTexture"/> is sampled between texels; both
/// clamp at the edges and have no mipmaps.</summary>
public enum TextureFilter
{
    /// <summary>The nearest texel: indices, lookup tables, cells.</summary>
    Nearest = 0,
    /// <summary>Bilinear: pictures.</summary>
    Linear = 1,
}

/// <summary>
/// One GPU texture an engine layer owns and fills itself, row by row: the
/// generic primitive under the radar picture and any later data or
/// external-picture layer (<see cref="IGlBridge.CreateTexture"/>,
/// <see cref="IGlBridge.UpdateTextureRows"/>, <see cref="IGlBridge.FreeTexture"/>).
/// <para><b>Owner's loop.</b> Every frame, before uploading:
/// <code>
/// if (texture.EnsureCreated()) upload every row   // new, or back after a context loss
/// else upload the rows that changed               // UpdateRows
/// </code>
/// A lost context takes the texture with it (<see cref="IsResident"/>
/// turns false on <see cref="IMapEngineHealth.ContextLost"/>); the restore's
/// first frame finds it gone, re-creates it under the same
/// <see cref="Id"/> and the owner re-uploads its data. Quad records that name
/// it (<see cref="QuadTexture"/>) need no rewrite: the renderer looks the
/// texture up when it draws.</para>
/// <para><b>Lifetime.</b> Construct it after the host's <c>Mount</c>: before,
/// and after the renderer is gone, the bridge answers no texture size.</para>
/// <para><b>Size.</b> A side is at most the GPU's
/// <see cref="IGlBridge.MaxTextureSize"/> (4096 on some tablets); a larger
/// picture is the owner's to split or downsample, and the constructor
/// refuses it.</para>
/// <para>Ids are never reused in the app, so a stale id never names another
/// owner's texture. <see cref="EnsureCreated"/> and <see cref="UpdateRows"/>
/// allocate nothing; the pixels cross as a view over the caller's memory
/// (an <see cref="ArraySegment{T}"/> such as
/// <see cref="Radar.RadarPolarImage.RowRun"/> converts to the span without
/// a copy).</para>
/// </summary>
public sealed class GpuTexture : IDisposable
{
    private static int s_lastId;

    private readonly IGlBridge _bridge;
    private readonly IMapEngineHealth _health;
    private readonly Action _onContextLost;
    private bool _disposed;

    /// <exception cref="ArgumentOutOfRangeException">A side under 1 or over
    /// the GPU's <see cref="IGlBridge.MaxTextureSize"/>, or an unknown
    /// format or filter.</exception>
    /// <exception cref="InvalidOperationException">No renderer answers a
    /// texture size (before the mount, or after it is gone).</exception>
    public GpuTexture(IGlBridge bridge, IMapEngineHealth health, int width, int height, TextureFormat format,
        TextureFilter filter)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(health);
        if (!Enum.IsDefined(format)) throw new ArgumentOutOfRangeException(nameof(format), format, "no such texture format");
        if (!Enum.IsDefined(filter)) throw new ArgumentOutOfRangeException(nameof(filter), filter, "no such texture filter");
        int max = bridge.MaxTextureSize();
        if (max < 1) throw new InvalidOperationException("no renderer answers a texture size: make the texture after the mount");
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, max);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, max);
        _bridge = bridge;
        _health = health;
        Width = width;
        Height = height;
        Format = format;
        Filter = filter;
        Id = Interlocked.Increment(ref s_lastId);
        _onContextLost = OnContextLost;
        health.ContextLost += _onContextLost;
    }

    /// <summary>The number the renderer keys the texture by.</summary>
    public int Id { get; }

    /// <summary>The <see cref="QuadRecord.Texture"/> value that draws this
    /// texture on a quad.</summary>
    public int QuadTexture => QuadRecord.CreatedTexture(Id);

    public int Width { get; }

    public int Height { get; }

    public TextureFormat Format { get; }

    public TextureFilter Filter { get; }

    /// <summary>Bytes per texel of <see cref="Format"/>.</summary>
    public int BytesPerTexel => BytesPer(Format);

    /// <summary>Bytes of one row: <see cref="Width"/> x <see cref="BytesPerTexel"/>.</summary>
    public int RowBytes => Width * BytesPerTexel;

    /// <summary>Whether the GPU holds the texture now (made, and no context
    /// lost since).</summary>
    public bool IsResident { get; private set; }

    /// <summary>Bytes per texel of a format.</summary>
    public static int BytesPer(TextureFormat format) => format switch
    {
        TextureFormat.Rgba8 => 4,
        TextureFormat.R8 => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "no such texture format"),
    };

    /// <summary>
    /// Makes the GPU texture when it holds none (first use, or after a
    /// context loss), clear (every byte 0). True when it was made now: the
    /// owner then uploads every row. False when it was resident already, or
    /// could not be made: the context is lost (the restore's frame tries
    /// again), or the GPU has no memory for it (each call tries again; an
    /// owner that sees it stay false may pick a smaller texture).
    /// </summary>
    public bool EnsureCreated()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsResident) return false;
        if (!_bridge.CreateTexture(Id, Width, Height, Format, Filter)) return false;
        IsResident = true;
        return true;
    }

    /// <summary>
    /// Replaces rows <paramref name="firstRow"/> to <paramref name="firstRow"/>
    /// + <paramref name="rowCount"/> - 1 with <paramref name="pixels"/>:
    /// tightly packed rows of <see cref="RowBytes"/>, top row first. Nothing
    /// crosses while the texture is not resident (the owner re-uploads
    /// everything after <see cref="EnsureCreated"/>), or for no rows.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Rows outside the texture.</exception>
    /// <exception cref="ArgumentException"><paramref name="pixels"/> is not
    /// <paramref name="rowCount"/> x <see cref="RowBytes"/> long.</exception>
    public void UpdateRows(int firstRow, int rowCount, ReadOnlySpan<byte> pixels)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(firstRow);
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstRow + (long)rowCount, Height, nameof(rowCount));
        if (pixels.Length != (long)rowCount * RowBytes)
        {
            throw new ArgumentException(
                $"{rowCount} rows of {RowBytes} bytes are {(long)rowCount * RowBytes} bytes, not {pixels.Length}", nameof(pixels));
        }
        if (!IsResident || rowCount == 0) return;
        _bridge.UpdateTextureRows(Id, firstRow, rowCount, pixels);
    }

    private void OnContextLost() => IsResident = false;

    /// <summary>Frees the GPU texture (when it holds one) and stops
    /// following the context. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _health.ContextLost -= _onContextLost;
        if (!IsResident) return;
        IsResident = false;
        _bridge.FreeTexture(Id);
    }
}
