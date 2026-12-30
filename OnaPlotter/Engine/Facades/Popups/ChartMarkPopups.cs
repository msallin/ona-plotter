using System.Buffers.Text;
using System.Globalization;
using System.Text;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The popup of a mark of an electronic chart, one per place: a lit buoy is a
/// buoy, a topmark and a light on one point, and a tap on any of them tells all.
/// Marks are of one place within <see cref="ChosenMark.NearOf"/>.
///
/// <para>Shown as an AtoN's popup is. It stays while the place has the same
/// symbol, in a finer or a coarser tile, and follows what is told there; it is
/// read again only when the marks were chosen again.</para>
/// </summary>
public sealed class ChartMarkPopups(S57Marks marks) : IPopupSource
{
    public IPopupFeature? Popup(in HitResult hit, WorldPoint at) =>
        marks.TryResolveHit(hit, out int mark) ? new Feature(marks, mark) : null;

    private sealed class Feature : IPopupFeature
    {
        private readonly S57Marks _marks;
        private readonly S57Symbol _symbol;
        private readonly float _depth;
        private WorldPoint _at;
        private int _zoom;
        // The choice the place was last found in, and the one it was read in.
        private long _version, _readIn = -1;
        private IReadOnlyList<ChartMarkFacts> _shown = [];

        public Feature(S57Marks marks, int mark)
        {
            _marks = marks;
            var chosen = marks.Chosen[mark];
            (_symbol, _depth, _at) = (chosen.Symbol, chosen.DepthM, chosen.At);
            _zoom = ZoomOf(mark);
            _version = marks.ChoiceVersion;
        }

        public double GapPx => PopupGaps.Marker;

        public bool AutoPan => false;

        public bool TapCloses => true;

        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            world = _at;
            changed = false;
            if (_marks.ChoiceVersion == _version) return true;
            int mark = Find();
            if (mark < 0) return false;
            _version = _marks.ChoiceVersion;
            world = _at = _marks.Chosen[mark].At;
            _zoom = ZoomOf(mark);
            var place = Place(mark);
            changed = !place.SequenceEqual(_shown);
            if (changed) _shown = place;
            _readIn = _version;
            return true;
        }

        public MapAnchored Content()
        {
            if (_readIn != _marks.ChoiceVersion)
            {
                int mark = Find();
                // The layer closes the box; the chart has nothing here to tell.
                if (mark < 0) throw new InvalidOperationException("the mark is not on the chart");
                _shown = Place(mark);
                _readIn = _marks.ChoiceVersion;
            }
            return new ChartMarkPopup(_shown);
        }

        // Two marks of one place have one box.
        public bool Is(IPopupFeature other) => other is Feature f && f._marks == _marks && IsNear(f._at, f._zoom);

        private int ZoomOf(int mark) => _marks.TileOf(mark).Tile.Z;

        private bool IsNear(WorldPoint at, int zoom)
        {
            // Also within one zoom, where the list keeps two marks a unit apart:
            // all that is told of one place belongs in one popup.
            double near = ChosenMark.NearOf(zoom, _zoom);
            return Math.Abs(at.X - _at.X) <= near && Math.Abs(at.Y - _at.Y) <= near;
        }

        // The mark this box was opened on, in the choice there is now; -1 once
        // it is gone.
        private int Find()
        {
            var chosen = _marks.Chosen;
            for (int i = 0; i < chosen.Length; i++)
            {
                var mark = chosen[i];
                if (mark.Symbol == _symbol && mark.DepthM.Equals(_depth) && IsNear(mark.At, ZoomOf(i))) return i;
            }
            return -1;
        }

        // What is told of the marks at the place of this one, each once.
        private List<ChartMarkFacts> Place(int at)
        {
            var chosen = _marks.Chosen;
            var place = new List<ChartMarkFacts>();
            for (int i = 0; i < chosen.Length; i++)
            {
                if (chosen[i].Symbol.Shape == S57Shape.Islet || !IsNear(chosen[i].At, ZoomOf(i))) continue;
                Tell(i, place);
            }
            return [.. place.OrderBy(RankOf).ThenBy(f => f.DepthM ?? double.NegativeInfinity)];
        }

        // Buoys and beacons, lights, topmarks and daymarks, hazards.
        private static int RankOf(ChartMarkFacts mark) => mark.Symbol.Family() switch
        {
            S57Family.Beacon or S57Family.Buoy => 0,
            S57Family.Flare => 1,
            S57Family.Topmark => 2,
            _ => 3,
        };

        // Chosen mark i, and those of its tile that are drawn as that one
        // (S57MarkList draws the same symbol, depth and place once): two
        // sectors of one colour are one flare, and both are told.
        private void Tell(int i, List<ChartMarkFacts> place)
        {
            if (!_marks.TryTileOf(i, out var tile, out var bytes)) return;
            var chosen = _marks.Chosen[i];
            var drawn = tile[chosen.Mark];
            foreach (ref readonly var mark in tile)
            {
                if (mark.Symbol != drawn.Symbol || !mark.DepthM.Equals(drawn.DepthM) || mark.X != drawn.X || mark.Y != drawn.Y) continue;
                var facts = Read(i, mark.Facts < 0 ? default : bytes[mark.Facts..]);
                if (!place.Contains(facts)) place.Add(facts);
            }
        }

        private ChartMarkFacts Read(int i, ReadOnlySpan<byte> bytes)
        {
            var mark = _marks.Chosen[i];
            var facts = new ChartMarkFacts(mark.Symbol.Shape, null);
            if (mark.Symbol.IsHazard)
            {
                float hidden = _marks.HiddenSounding(i);
                facts = facts with
                {
                    DepthM = float.IsNaN(mark.DepthM) ? null : mark.DepthM,
                    SoundingM = float.IsNaN(hidden) ? null : hidden,
                };
            }
            if (bytes.IsEmpty) return facts with { Incomplete = true };
            var reader = new S57FactReader(bytes);
            facts = facts with { Class = reader.Class };
            while (reader.TryRead(out var fact, out double number, out var text))
            {
                facts = fact switch
                {
                    S57Fact.Name => facts with { Name = Text(number, text) },
                    S57Fact.Shape => facts with { Shape = Text(number, text) },
                    S57Fact.Colour => facts with { Colours = Text(number, text) },
                    S57Fact.Pattern => facts with { Patterns = Text(number, text) },
                    S57Fact.Category => facts with { Category = Text(number, text) },
                    S57Fact.Rhythm => facts with { Rhythm = Text(number, text) },
                    S57Fact.Group => facts with { Group = Text(number, text) },
                    S57Fact.Period => facts with { PeriodS = Number(number, text) },
                    S57Fact.Height => facts with { HeightM = Number(number, text) },
                    S57Fact.Range => facts with { RangeM = Unit.NauticalMiles.ToSi(Number(number, text)) },
                    S57Fact.SectorFrom => facts with { SectorFromDeg = Number(number, text) },
                    S57Fact.SectorTo => facts with { SectorToDeg = Number(number, text) },
                    S57Fact.Orientation => facts with { OrientationDeg = Number(number, text) },
                    S57Fact.WaterLevel => facts with { WaterLevel = Text(number, text) },
                    S57Fact.DepthQuality => facts with { DepthQuality = Text(number, text) },
                    S57Fact.Visibility => facts with { Visibility = Text(number, text) },
                    S57Fact.Status => facts with { Status = Text(number, text) },
                    S57Fact.Note => facts with { Note = Text(number, text) },
                    _ => facts,
                };
            }
            return facts;
        }

        // A code may be a number or a text in the tile, a measure too.
        private static string Text(double number, ReadOnlySpan<byte> text) =>
            text.IsEmpty ? number.ToString(CultureInfo.InvariantCulture) : Encoding.UTF8.GetString(text);

        private static double? Number(double number, ReadOnlySpan<byte> text)
        {
            if (!text.IsEmpty && !(Utf8Parser.TryParse(text, out number, out int read) && read == text.Length)) return null;
            return double.IsFinite(number) ? number : null;
        }
    }
}
