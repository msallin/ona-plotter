using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

internal static class MvtTileIndexSearch
{
    /// <summary>The first layer named <paramref name="name"/>; -1 for
    /// none.</summary>
    public static int FindLayer(this MvtTileIndex index, byte[] tile, string name)
    {
        for (int i = 0; i < index.LayerCount; i++) if (index.LayerNamed(tile, i, name)) return i;
        return -1;
    }
}
