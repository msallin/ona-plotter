using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Layers.Anchor;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine;

/// <summary>What the renderer was given, without what may differ between
/// two sessions showing the same: batch and texture numbers, the split
/// into batches, their origins and the order inside one draw order.</summary>
internal static class SessionScene
{
    /// <summary>One thing drawn: where (world pixels at the zoom), the
    /// numbers compared with a tolerance, and what must match exactly.</summary>
    internal readonly record struct Item(double X, double Y, double A, double B, double C, double D);

    private static readonly float[] NoFilter = [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0];

    /// <param name="rig">The session, at rest.</param>
    /// <param name="everything">Also what the past decides (the placed labels
    /// with their leader lines, the anchor's swing trail, the view) and the
    /// radar; all but the pulse of a MOB, which never rests.</param>
    public static SortedDictionary<string, List<Item>> Read(SessionRig rig, bool everything = false)
    {
        var bridge = rig.Bridge;
        var layers = rig.Session.Layers;
        var ais = (AisLayer)layers.Ais;
        var waypoints = (WaypointLayer)layers.Waypoints;
        var anchor = (AnchorLayer)layers.Anchor;
        var own = (OwnShipLayer)layers.OwnShip;
        var skipped = new HashSet<int> { waypoints.Overlay.Pulses.Value };
        if (!everything)
            skipped.UnionWith([waypoints.Labels.Leaders.Value, ais.Labels.Leaders.Value, anchor.Labels.Leaders.Value, own.Labels.Leaders.Value]);
        for (long chunk = 0; !everything && chunk < anchor.Figures.Trail.Batch.ChunkCount; chunk++)
            if (anchor.Figures.Trail.Batch.TryGetChunk(chunk, out var trail)) skipped.Add(trail.Value);
        // A clipped server track runs on outside the view as far as the
        // view it was last clipped for did.
        var track = (OwnTrackLayer)layers.Track;
        var server = new HashSet<int>();
        for (long chunk = 0; track.Clip is not null && chunk < track.ServerBatch.ChunkCount; chunk++)
            if (track.ServerBatch.TryGetChunk(chunk, out var part)) server.Add(part.Value);
        double scale = rig.Host.Camera.Scale;
        var orders = new Dictionary<int, double>();
        foreach (ref readonly var batch in rig.Host.Scene.InDrawOrder()) orders[batch.Handle.Value] = batch.Order;
        var items = new SortedDictionary<string, List<Item>>(StringComparer.Ordinal);
        if (everything)
        {
            var camera = rig.Host.Camera;
            Add(items, "camera", new Item(camera.Center.X * scale, camera.Center.Y * scale, camera.BearingDeg, 100 * camera.Zoom, 0, 0));
        }
        foreach (int handle in bridge.DrawOrder)
        {
            if (skipped.Contains(handle) || !bridge.Batches.TryGetValue(handle, out var b)) continue;
            if (!everything && (b.Slot is SceneSlot.Labels or SceneSlot.MapNames or SceneSlot.RadarSweep)) continue;
            if (!everything && b.Slot == SceneSlot.Routes && orders[handle] == RadarPicture.RingsOrder) continue;
            string batch = string.Create(CultureInfo.InvariantCulture, $"{b.Slot} {b.Kind} {orders.GetValueOrDefault(handle, double.NaN)}");
            switch (b.Kind)
            {
                case BatchKind.Lines: Lines(items, batch, b, scale, server.Contains(handle) ? rig.Host.Camera : null); break;
                case BatchKind.Triangles: Triangles(items, batch, b, b.Records, scale); break;
                case BatchKind.IndexedTriangles: Triangles(items, batch, b, IndexedTriangles.Vertices(b.Records), scale); break;
                case BatchKind.TexturedQuads: Quads(items, batch, b, scale, rig, placedLabels: everything); break;
                case BatchKind.RadarPolar: Radar(items, batch, b, scale, bridge); break;
            }
        }
        Labels(items, scale, layers.Disposables.OfType<ILabelSource>().Where(s => s is not RadarLayer)
            .Append(ais.Candidates).Append(((AtonLayer)layers.Aton).Set).Append(((MarinePoiLayer)layers.MarinePoi).Set).Append(((CrowsNestLayer)layers.CrowsNest).Set).Distinct());
        foreach (var (slot, matrix) in bridge.SlotMatrices.Where(m => !m.Value.AsSpan().SequenceEqual(NoFilter)))
            Add(items, $"filter {slot} {string.Join(' ', matrix)}", default);
        foreach (string url in bridge.Sources.Values) Add(items, "source " + url, default);
        // One by one: their order is the order the charts first came in.
        foreach (string credit in (bridge.Attribution ?? "").Split(", ")) Add(items, "attribution " + credit, default);
        return items;
    }

    private static void Add(SortedDictionary<string, List<Item>> items, string key, Item item)
    {
        if (!items.TryGetValue(key, out var list)) items[key] = list = [];
        list.Add(item);
    }

    private static string Hex(float bits) => BitConverter.SingleToInt32Bits(bits).ToString("X8", CultureInfo.InvariantCulture);

    private static void Lines(SortedDictionary<string, List<Item>> items, string batch, FakeGlBridge.Batch b, double scale, MapCamera? onlyInView)
    {
        for (int i = 0; i < b.Records.Length; i += LineRecord.Floats)
        {
            var r = b.Records.AsSpan(i, LineRecord.Floats);
            if (onlyInView is { } camera && !(InView(camera, b.Origin.X + r[LineRecord.X0], b.Origin.Y + r[LineRecord.Y0])
                && InView(camera, b.Origin.X + r[LineRecord.X1], b.Origin.Y + r[LineRecord.Y1]))) continue;
            string key = string.Create(CultureInfo.InvariantCulture,
                $"{batch} {r[LineRecord.Width]} {r[LineRecord.Dash]} {r[LineRecord.Gap]} {Hex(r[LineRecord.Color])}");
            Add(items, key, new Item((b.Origin.X + r[LineRecord.X0]) * scale, (b.Origin.Y + r[LineRecord.Y0]) * scale,
                (b.Origin.X + r[LineRecord.X1]) * scale, (b.Origin.Y + r[LineRecord.Y1]) * scale,
                // Only a dash shows how far along its line it is; a trail
                // counts from its first point ever, not the first left.
                r[LineRecord.Dash] > 0 && b.Slot != SceneSlot.Tracks ? r[LineRecord.Length] * scale : 0, 0));
        }
    }

    // By a pixel, so that rounding does not decide.
    private static bool InView(MapCamera camera, double x, double y)
    {
        var p = camera.WorldToScreen(new WorldPoint(x, y));
        return p.X > 1 && p.Y > 1 && p.X < camera.ViewportWidth - 1 && p.Y < camera.ViewportHeight - 1;
    }

    private static void Triangles(SortedDictionary<string, List<Item>> items, string batch, FakeGlBridge.Batch b,
        ReadOnlySpan<float> vertices, double scale)
    {
        for (int i = 0; i < vertices.Length; i += TriangleVertex.Floats)
        {
            var r = vertices.Slice(i, TriangleVertex.Floats);
            Add(items, batch + " " + Hex(r[TriangleVertex.Color]), new Item((b.Origin.X + r[TriangleVertex.X]) * scale,
                (b.Origin.Y + r[TriangleVertex.Y]) * scale, 0, 0, 0, 0));
        }
    }

    private static void Quads(SortedDictionary<string, List<Item>> items, string batch, FakeGlBridge.Batch b, double scale, SessionRig rig, bool placedLabels)
    {
        for (int i = 0; i < b.Records.Length; i += QuadRecord.Floats)
        {
            var r = b.Records.AsSpan(i, QuadRecord.Floats);
            int texture = MemoryMarshal.Cast<float, int>(r)[QuadRecord.Texture];
            if (texture == QuadRecord.GlyphTexture && !placedLabels) continue;
            string what = texture switch
            {
                QuadRecord.AtlasTexture => "sprite " + Sprite(rig.Bridge, r[QuadRecord.U0], r[QuadRecord.V0]),
                QuadRecord.GlyphTexture => "text " + Text(rig.Bridge.LabelSlots, rig.Bridge.LabelTexture, r[QuadRecord.U0], r[QuadRecord.V0]),
                QuadRecord.MapNameTexture => "name " + Text(rig.Bridge.MapNameSlots, rig.Bridge.MapNameTexture, r[QuadRecord.U0], r[QuadRecord.V0]),
                > 0 => "tile " + rig.Tiles.GetValueOrDefault(texture, "unknown") + string.Create(CultureInfo.InvariantCulture,
                    $" {r[QuadRecord.U0]:F4} {r[QuadRecord.V0]:F4} {r[QuadRecord.U1]:F4} {r[QuadRecord.V1]:F4}"),
                _ => "texture",
            };
            string key = string.Create(CultureInfo.InvariantCulture,
                $"{batch} {what} {Hex(r[QuadRecord.Color])} {r[QuadRecord.NorthUp]} {r[QuadRecord.OffsetX]:F2} {r[QuadRecord.OffsetY]:F2} {r[QuadRecord.OffsetW]:F2} {r[QuadRecord.OffsetH]:F2}");
            Add(items, key, new Item((b.Origin.X + r[QuadRecord.X]) * scale, (b.Origin.Y + r[QuadRecord.Y]) * scale,
                r[QuadRecord.W] * scale, r[QuadRecord.H] * scale, 100 * r[QuadRecord.Rotation], 0));
        }
    }

    // The spec of the sprite the fake atlas put at these corners.
    private static string Sprite(FakeGlBridge bridge, float u0, float v0)
    {
        int entry = bridge.AtlasEntryAt(u0, v0);
        var spec = bridge.AtlasSprites.AsSpan(entry * SpriteSpec.Stride, SpriteSpec.Stride);
        var text = new StringBuilder();
        foreach (double d in spec) text.Append(CultureInfo.InvariantCulture, $"{d} ");
        return text.ToString();
    }

    // The text the renderer drew where this corner of the label texture is.
    private static string Text(List<(string Text, int Look, int X, int Y, int W, int H)> slots, (int Width, int Height) texture, float u0, float v0)
    {
        double x = u0 * texture.Width, y = v0 * texture.Height;
        return slots.Single(s => Math.Abs(s.X - x) < 0.5 && Math.Abs(s.Y - y) < 0.5).Text;
    }

    // By the bytes of its textures, whatever their numbers.
    private static void Radar(SortedDictionary<string, List<Item>> items, string batch, FakeGlBridge.Batch b, double scale, FakeGlBridge bridge)
    {
        var ids = MemoryMarshal.Cast<float, int>(b.Records);
        var textures = new StringBuilder();
        foreach (int at in (int[])[RadarRecord.Lut, RadarRecord.Origins, .. Enumerable.Range(RadarRecord.Part0, RadarRecord.MaxParts)])
            if (ids[at] != 0) textures.Append(Convert.ToHexString(SHA256.HashData(bridge.CreatedTextures[ids[at]].Bytes))).Append(' ');
        Add(items, $"{batch} {textures}{string.Join(' ', b.Records[RadarRecord.Spokes..RadarRecord.Origins])} {b.Records[RadarRecord.Extent]} {b.Records[RadarRecord.CentreY]}",
            new Item((b.Origin.X + b.Records[RadarRecord.X0]) * scale, (b.Origin.Y + b.Records[RadarRecord.Y0]) * scale,
                (b.Origin.X + b.Records[RadarRecord.X1]) * scale, (b.Origin.Y + b.Records[RadarRecord.Y1]) * scale, 0, 0));
    }

    private static void Labels(SortedDictionary<string, List<Item>> items, double scale, IEnumerable<ILabelSource> sources)
    {
        foreach (var source in sources)
        {
            foreach (ref readonly var c in source.LabelCandidates)
            {
                if (c.Look is LabelLook.CpaDanger or LabelLook.CpaWarn && source is OnaPlotter.Engine.Map.Ais.AisLabelCandidates) continue;
                Add(items, string.Create(CultureInfo.InvariantCulture,
                    $"label {source.GetType().Name} {c.Text} {c.Look} {c.Priority} {c.Align} {c.OffsetXPx} {c.OffsetYPx} {c.SymbolSizePx}"),
                    new Item(c.Anchor.X * scale, c.Anchor.Y * scale, 0, 0, 0, 0));
            }
        }
    }

    private static bool Near(in Item a, in Item b)
    {
        const double Px = 0.6;
        return Math.Abs(a.X - b.X) < Px && Math.Abs(a.Y - b.Y) < Px && Math.Abs(a.A - b.A) < Px && Math.Abs(a.B - b.B) < Px
            && Math.Abs(a.C - b.C) < Px + 1e-3 * Math.Abs(b.C) && Math.Abs(a.D - b.D) < Px;
    }

    // The first of the nearest: small shapes have corners closer
    // together than the tolerance.
    private static int Nearest(List<Item> items, in Item item)
    {
        int found = -1;
        double least = double.PositiveInfinity;
        for (int i = 0; i < items.Count && least > 1e-3; i++)
        {
            var o = items[i];
            if (!Near(item, o)) continue;
            double d = Math.Abs(item.X - o.X) + Math.Abs(item.Y - o.Y) + Math.Abs(item.A - o.A) + Math.Abs(item.B - o.B);
            if (d < least) (found, least) = (i, d);
        }
        return found;
    }

    /// <summary>What one scene has and the other has not; null when they
    /// are the same.</summary>
    public static string? Difference(SortedDictionary<string, List<Item>> a, SortedDictionary<string, List<Item>> b)
    {
        var text = new StringBuilder();
        foreach (string key in a.Keys.Union(b.Keys))
        {
            List<Item> onlyA = [];
            List<Item> onlyB = [.. b.GetValueOrDefault(key) ?? []];
            foreach (var item in a.GetValueOrDefault(key) ?? [])
            {
                int found = Nearest(onlyB, item);
                if (found >= 0) onlyB.RemoveAt(found);
                else onlyA.Add(item);
            }
            if (onlyA.Count > 0)
                text.Append(CultureInfo.InvariantCulture, $"\n  {onlyA.Count} only in the first: {key} {onlyA[0]}");
            if (onlyB.Count > 0)
                text.Append(CultureInfo.InvariantCulture, $"\n  {onlyB.Count} only in the second: {key} {onlyB[0]}");
            if (text.Length > 3000) break;
        }
        return text.Length == 0 ? null : "the scenes differ:" + text;
    }
}
