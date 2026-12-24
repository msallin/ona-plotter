using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>A selection made from scratch, and one covering as a list: how
/// the tests ask the pyramid.</summary>
internal static class TilePyramidTestExtensions
{
    extension(TilePyramid)
    {
        public static TileSelection Select(MapCamera camera, ChartTileSource source, int rings,
            Func<TileId, TileState> stateOf, TileSelection into)
        {
            TilePyramid.Reselect(camera, source, rings, stateOf, into, keepIfSameTiles: false);
            return into;
        }

        /// <summary>The tiles at one zoom meeting the viewport grown by
        /// <paramref name="rings"/> tile widths, one per world copy.</summary>
        public static IReadOnlyList<PlacedTile> Covering(MapCamera camera, int z, int rings, ChartTileSource? source = null)
        {
            var result = new List<PlacedTile>();
            if (TilePyramid.Cover(camera, z, rings, source, result, null) < 0)
                throw new InvalidOperationException($"tile zoom {z} is too far above camera zoom {camera.Zoom}");
            return result;
        }
    }
}
