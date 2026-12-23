using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>Loaded tiles on a texture page of their own, for the tests that
/// are not about pages: evicting one frees exactly its bytes.</summary>
internal static class TileReplies
{
    private static int _page;

    public static ReadOnlySpan<TileKey> Add(this TileCache cache, TileKey key, int widthPx, int heightPx) =>
        cache.Add(key, widthPx, heightPx, page: Interlocked.Increment(ref _page), pageLayers: 1);

    public static void OnTileLoaded(this MapFrame frame, int id, int widthPx, int heightPx, double nowMs) =>
        frame.OnTileLoaded(id, widthPx, heightPx, page: id, pageLayers: 1, nowMs);

    public static void OnTileLoaded(this IGlRendererEvents events, int id, int widthPx, int heightPx, double nowMs) =>
        events.OnTileLoaded(id, widthPx, heightPx, page: id, pageLayers: 1, nowMs);
}
