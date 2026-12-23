using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Radar;

/// <summary>
/// How a radar picture's rows (one per spoke) are spread over cell
/// textures no taller than the GPU's <c>MAX_TEXTURE_SIZE</c>: an 8192-spoke
/// radar fits one texture on a GPU of 8192 or more, two on one of 4096 (some
/// tablets), four on WebGL2's smallest (2048). The parts take equal shares,
/// the last the remainder, so each part is one row run of the picture and
/// uploads straight from <see cref="Engine.Radar.RadarPolarImage.RowRun"/>,
/// no copy, no downsampling: every spoke keeps its row.
/// <para>Example: 8192 spokes at a 4096 limit: 2 parts of 4096 rows; 3000
/// spokes at 2048: 2 parts of 1500.</para>
/// </summary>
public readonly record struct RadarTextureSplit(int Spokes, int Parts, int RowsPerPart)
{
    /// <summary>The split of <paramref name="spokes"/> rows under a
    /// <paramref name="maxTextureSize"/> limit; false when even
    /// <see cref="RadarRecord.MaxParts"/> parts cannot hold them (a GPU
    /// below WebGL2's 2048 minimum, or no renderer: a limit under 1).</summary>
    public static bool TryFor(int spokes, int maxTextureSize, out RadarTextureSplit split)
    {
        split = default;
        if (spokes < 1 || maxTextureSize < 1) return false;
        int parts = (spokes + maxTextureSize - 1) / maxTextureSize;
        if (parts > RadarRecord.MaxParts) return false;
        split = new RadarTextureSplit(spokes, parts, (spokes + parts - 1) / parts);
        return true;
    }

    /// <summary>The first picture row of part <paramref name="part"/>.</summary>
    public int FirstRow(int part) => part * RowsPerPart;

    /// <summary>Rows in part <paramref name="part"/>.</summary>
    public int RowsIn(int part) => Math.Min(RowsPerPart, Spokes - FirstRow(part));
}
