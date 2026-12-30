using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>The kinds of harbour that another layer of the chart shows with their
/// names.</summary>
internal readonly record struct OthersNames(bool Marinas, bool Harbours)
{
    public bool Has(NameClass name) => name switch
    {
        NameClass.Marina => Marinas,
        NameClass.Harbour => Harbours,
        _ => false,
    };
}

/// <summary>
/// Which of the names on the drawn vector tiles may be on the chart for a view,
/// most important first (<see cref="NameClass"/>). A name is left out:
/// <list type="bullet">
/// <item>below the zoom its class starts at (<see cref="OsmBaseNames"/>);</item>
/// <item>beyond the <see cref="Reach"/> of the view;</item>
/// <item>of a river or a bay shorter on screen than the name;</item>
/// <item>where a base chart lies over the map, which has names itself
/// (<see cref="TileLayers.IsCovered"/>);</item>
/// <item>when a more important one with the same text is near: a town and its
/// ferry terminal, a river in each tile it runs through, a tile and the coarser
/// one still standing in beside it.</item>
/// </list>
/// Of what is left the first <see cref="MaxNames"/> are taken, and no more of a
/// class than its share (<see cref="OsmBaseNames.Appearance.Most"/>), so that the
/// hundred sounds of an archipelago leave room for its villages.
///
/// <para>A river is named once, at the piece of it nearest the middle of the view
/// where no name taken before is in the way; the rivers with the most of their
/// course on the tiles go first.</para>
///
/// <para>Allocation free once its buffers have grown. Not thread safe.</para>
/// </summary>
internal sealed class MapNameList : ILabelSource
{
    /// <summary>Several times what finds room on a large screen. It bounds the
    /// texture and the time the names take.</summary>
    public const int MaxNames = 200;

    // Of those to choose from: a large screen over a city has some 500. It
    // bounds what a tile made to do harm costs in the one step of a rebuild.
    private const int MaxFound = 4_000;

    // How far the names reach, as a share of the way from the middle of the
    // view to its corner.
    private const double ReachShare = 1.25;

    // About a letter of a name's look, and its height with what the placer
    // keeps clear.
    private const double LetterPx = 6;
    private const double HeightPx = 18;

    // Up or down, clear of a chip of two lines on the place itself.
    internal const float AsidePx = 28;

    // Importance: the class, then the rank, then the longer course, then the
    // piece of it nearer the middle of the view. Of one name in two tiles the
    // finer one's.
    private record struct Found(int Importance, float Course, float FromMiddle, int TileZoom, TileName Name)
    {
        public static readonly Comparison<Found> MostImportantFirst = static (a, b) =>
        {
            int order = a.Importance.CompareTo(b.Importance);
            if (order == 0) order = b.Course.CompareTo(a.Course);
            if (order == 0) order = a.FromMiddle.CompareTo(b.FromMiddle);
            if (order == 0) order = b.TileZoom.CompareTo(a.TileZoom);
            return order != 0 ? order : a.Name.Key.CompareTo(b.Name.Key);
        };
    }

    private Found[] _found = [];
    private int _foundCount;
    private readonly int[] _ofClass = new int[Enum.GetValues<NameClass>().Length];
    private LabelCandidate[] _names = new LabelCandidate[MaxNames];
    private LabelCandidate[] _next = new LabelCandidate[MaxNames];
    private readonly long[] _textKeys = new long[MaxNames];
    private readonly ScreenPoint[] _places = new ScreenPoint[MaxNames];
    // Of the pieces of one river together, by the text.
    private readonly Dictionary<long, float> _courses = [];
    private int _count;

    public long LabelVersion { get; private set; }

    public ReadOnlySpan<LabelCandidate> LabelCandidates => _names.AsSpan(0, _count);

    int ILabelSource.DangerCount => 0;

    /// <summary>How far from the middle of the view the names reach, in world
    /// units, whichever way the chart is turned.</summary>
    public static double Reach(MapCamera camera) => ReachShare * HalfDiagonal(camera);

    /// <summary>How far the view may move before names are missing at its
    /// edge.</summary>
    public static double Slack(MapCamera camera) => (ReachShare - 1) / 2 * HalfDiagonal(camera);

    private static double HalfDiagonal(MapCamera camera) =>
        Math.Sqrt(camera.ViewportWidth * camera.ViewportWidth + camera.ViewportHeight * camera.ViewportHeight) / 2 / camera.Scale;

    public void Clear()
    {
        if (_count == 0) return;
        _names.AsSpan(0, _count).Clear();
        _count = 0;
        LabelVersion++;
    }

    /// <summary>Takes the names for the view; the version stays when they are
    /// the ones it has.</summary>
    /// <param name="others">What another layer names, which is left
    /// out.</param>
    public void Rebuild(TileLayers layers, VectorTiles tiles, MapCamera camera, OthersNames others)
    {
        _foundCount = 0;
        foreach (var layer in layers.Layers)
            if (layer.IsVector) Collect(layer, layers, tiles, camera, others);
        MeasureCourses();
        _found.AsSpan(0, _foundCount).Sort(Found.MostImportantFirst);
        int count = Choose(camera);
        _found.AsSpan(0, _foundCount).Clear();

        if (_next.AsSpan(0, count).SequenceEqual(LabelCandidates))
        {
            _next.AsSpan(0, count).Clear();
            return;
        }
        (_names, _next) = (_next, _names);
        _next.AsSpan(0, _count).Clear();
        _count = count;
        LabelVersion++;
    }

    private void Collect(TileLayer layer, TileLayers layers, VectorTiles tiles, MapCamera camera, OthersNames others)
    {
        double reach = Reach(camera);
        int zoom = (int)TilePyramid.WholeZoom(camera.Zoom);
        foreach (var place in layer.Tiles.Selection.Draw)
        {
            foreach (ref readonly var name in tiles.FeaturesOf(new TileKey(layer.Source, place.Id)).Names.AsSpan())
            {
                if (zoom < OsmBaseNames.Of(name.Class).MinZoom || others.Has(name.Class)
                    || (name.Length > 0 && name.Length * camera.Scale < name.Text.Length * LetterPx)) continue;
                double fromMiddle = Distance(WorldWrap.NearView(name.Anchor, camera), camera.Center);
                if (fromMiddle > reach || layers.IsCovered(layer, name.Anchor)) continue;
                if (_foundCount == MaxFound) return;
                Buffers.EnsureCapacityKeeping(ref _found, _foundCount + 1);
                _found[_foundCount++] = new Found((int)name.Class << 16 | name.Rank, 0, name.IsPiece ? (float)fromMiddle : 0, place.Id.Z, name);
            }
        }
    }

    // A brook has as much in one tile as the Elbe, but only the Elbe runs
    // through them all.
    private void MeasureCourses()
    {
        _courses.Clear();
        foreach (ref readonly var found in _found.AsSpan(0, _foundCount))
            if (found.Name.IsPiece) _courses[found.Name.TextKey] = _courses.GetValueOrDefault(found.Name.TextKey) + found.Name.Length;
        foreach (ref var found in _found.AsSpan(0, _foundCount))
            if (found.Name.IsPiece) found.Course = _courses[found.Name.TextKey];
    }

    private int Choose(MapCamera camera)
    {
        Array.Clear(_ofClass);
        double nearPx = Math.Min(camera.ViewportWidth, camera.ViewportHeight);
        int count = 0;
        for (int i = 0; i < _foundCount && count < MaxNames; i++)
        {
            var name = _found[i].Name;
            var look = OsmBaseNames.Of(name.Class);
            ref int ofClass = ref _ofClass[(int)name.Class];
            if (ofClass == look.Most || IsNamed(name, count, nearPx, camera) || (name.IsPiece && !HasRoom(name, count, camera))) continue;
            ofClass++;
            _textKeys[count] = name.TextKey;
            _places[count] = PlaceOf(name.Anchor, camera);
            _next[count++] = new LabelCandidate(name.Key, name.Anchor, 0, 0, LabelAlign.Center, look.Priority, look.Look, name.Text, 0)
            {
                // Beside an alarm at the harbour mouth the town still says where that is.
                AsideYPx = look.Priority == LabelPriority.PlaceMajor ? AsidePx : 0,
            };
        }
        return count;
    }

    // Whether a name taken already says the same nearby.
    private bool IsNamed(in TileName name, int count, double nearPx, MapCamera camera)
    {
        for (int from = 0; from < count;)
        {
            int next = _textKeys.AsSpan(from, count - from).IndexOf(name.TextKey);
            if (next < 0) return false;
            from += next + 1;
            if (_next[from - 1].Key == name.Key || (_places[from - 1] - PlaceOf(name.Anchor, camera)).Length < nearPx) return true;
        }
        return false;
    }

    private static ScreenPoint PlaceOf(WorldPoint anchor, MapCamera camera) => camera.WorldToScreen(WorldWrap.NearView(anchor, camera));

    // Whether a piece of a river is in view and clear of the names taken, which
    // go before it: another piece may be.
    private bool HasRoom(in TileName name, int count, MapCamera camera)
    {
        var at = PlaceOf(name.Anchor, camera);
        if (at.X < 0 || at.Y < 0 || at.X > camera.ViewportWidth || at.Y > camera.ViewportHeight) return false;
        for (int i = 0; i < count; i++)
        {
            if (Math.Abs(_places[i].Y - at.Y) < HeightPx
                && Math.Abs(_places[i].X - at.X) < (_next[i].Text.Length + name.Text.Length) * LetterPx / 2) return false;
        }
        return true;
    }

    private static double Distance(WorldPoint a, WorldPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
