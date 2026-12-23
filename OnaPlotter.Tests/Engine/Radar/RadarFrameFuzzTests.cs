using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Radar.RadarStreamStateMachineTests;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// Seeded random spoke frames, sound and damaged (flipped bits, cut and
/// joined frames, stray bytes, varints that never end, fields of a newer
/// server), with changes of range, heading, trim, bearing source and
/// clutter filter in between.
/// <list type="bullet">
/// <item>Through <see cref="RadarFrameProcessor"/> into a
/// <see cref="RadarPolarImage"/>, against a naive model written from the
/// wire format and the paint rules: the same frames decode, the same spokes
/// are taken and refused, range and antenna agree, every picture cell holds
/// the model's byte, and the rows reported as changed bring a copy up to the
/// picture.</item>
/// <item>Through <see cref="GlRadarLayer"/> and its socket, with the boat,
/// the chart, the stream and the GPU context changing as well: nothing
/// throws or logs an error, what is drawn is finite, and the GPU holds the
/// picture's cells.</item>
/// </list>
/// <c>ONA_FUZZ_SEEDS</c> sets the number of seeds of each.
/// </summary>
public class RadarFrameFuzzTests
{
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;

    [Test]
    public async Task Damaged_Frames_Paint_What_The_Wire_Format_And_The_Paint_Rules_Say()
    {
        var reached = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int run = 0; run < Runs; run++)
            await Assert.That(new PictureFuzz(0x4AD0_0000 + run, reached).Run()).IsNull();
        await Assert.That(Missing(reached, Runs / 4,
            "painted", "bad frame", "refused", "unplaced", "value past 32 bits", "empty data", "bad angle",
            "range changed", "antenna", "aged out", "filled", "wire bearing", "old kept", "old cleared", "reset")).IsEqualTo("");
    }

    [Test]
    public async Task Damaged_Frames_Never_Break_The_Radar_Layer()
    {
        var reached = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int run = 0; run < Runs; run++)
            await Assert.That(await new LayerFuzz(0x4AD1_0000 + run, reached).Run()).IsNull();
        await Assert.That(Missing(reached, Runs / 4,
            "drawn", "echoes on the GPU", "no fix", "reconnected", "context lost", "stopped", "paused", "rings")).IsEqualTo("");
    }

    // The states of `names` reached fewer than `least` times.
    private static string Missing(SortedDictionary<string, int> reached, int least, params string[] names) =>
        string.Join(", ", names.Where(n => reached.GetValueOrDefault(n) < least).Select(n => $"{n} {reached.GetValueOrDefault(n)}"));

    // The seed brings the bytes back; a short frame is worth reading here.
    private static string Describe(string what, byte[] frame) =>
        $"frame {what}, {frame.Length} bytes" + (frame.Length <= 80 ? $": {Convert.ToHexString(frame)}" : "");

    /// <summary>Random frames of a turning antenna.</summary>
    private sealed class FrameSource(Random rng, int spokes, int length)
    {
        private int _angle;
        private uint _range = 1852;
        private byte[]? _last;

        public byte[] Next(out string what)
        {
            byte[] frame = Sound();
            what = "sound";
            for (int damage = rng.Next(4) == 0 ? rng.Next(1, 4) : 0; damage > 0; damage--) frame = Damaged(frame, ref what);
            return frame;
        }

        private byte[] Sound()
        {
            if (rng.Next(12) == 0) _range = (uint)rng.Next(0, 6) switch { 0 => 0, 1 => uint.MaxValue, var r => r * 926 };
            var frame = new List<byte>();
            for (int k = rng.Next(1, 24); k > 0; k--)
            {
                _angle += rng.Next(20) switch { 0 => rng.Next(spokes), < 4 => 2, < 6 => 3, 6 => -1, _ => 1 };
                _angle = ((_angle % spokes) + spokes) % spokes;
                byte[] body = Spoke();
                frame.Add((2 << 3) | 2);
                RadarFrames.Varint(frame, (ulong)body.Length);
                frame.AddRange(body);
                if (rng.Next(20) == 0) Unknown(frame, rng.Next(8, 40));
            }
            return _last = [.. frame];
        }

        private byte[] Spoke()
        {
            uint angle = rng.Next(40) == 0 ? (uint)rng.Next(spokes, spokes * 2 + 1) : (uint)_angle;
            uint? bearing = rng.Next(4) switch
            {
                0 => null,
                1 when rng.Next(8) == 0 => (uint)rng.NextInt64(1L << 32),
                _ => (uint)((_angle + spokes / 3) % spokes),
            };
            byte[] data = new byte[rng.Next(12) switch { 0 => 0, 1 => rng.Next(1, length + 2), 2 => length * 2 + 1, _ => length }];
            for (int run = rng.Next(4); run > 0 && data.Length > 0; run--)
            {
                byte value = (byte)(rng.Next(4) switch { 0 => rng.Next(256), 1 => rng.Next(16, 20), _ => rng.Next(9) });
                int from = rng.Next(data.Length);
                data.AsSpan(from, Math.Min(rng.Next(1, 12), data.Length - from)).Fill(value);
            }
            bool placed = rng.Next(3) == 0;
            var body = new List<byte>(RadarFrames.EncodeSpoke(new TestSpoke(angle, _range, data, bearing,
                placed ? Coordinate(54.3233, 90) : null, placed && rng.Next(10) != 0 ? Coordinate(10.1394, 180) : null,
                rng.Next(3) == 0 ? (ulong)rng.NextInt64() : null)));
            // A field of a newer server, a repeated one, one past 32 bits.
            if (rng.Next(12) == 0) Unknown(body, rng.Next(1, 20));
            if (rng.Next(30) == 0)
            {
                body.Add((byte)(rng.Next(1, 4) << 3));
                RadarFrames.Varint(body, (ulong)rng.NextInt64(rng.Next(2) == 0 ? spokes : long.MaxValue));
            }
            // A time around the 64 bits a varint holds.
            if (rng.Next(60) == 0) body.AddRange([4 << 3, .. Enumerable.Repeat((byte)0x80, 9), (byte)rng.Next(3)]);
            return [.. body];
        }

        private double Coordinate(double at, double limit) => rng.Next(12) switch
        {
            0 => double.NaN,
            1 => double.PositiveInfinity,
            2 => 0,
            3 => limit,
            4 => limit * 1.5,
            5 => double.MaxValue,
            _ => at + rng.NextDouble() * 0.0002,
        };

        private void Unknown(List<byte> into, int field)
        {
            int wire = rng.Next(3) switch { 0 => 0, 1 => 1, _ => rng.Next(2) == 0 ? 2 : 5 };
            RadarFrames.Varint(into, ((ulong)field << 3) | (uint)wire);
            int bytes = wire switch { 1 => 8, 5 => 4, 2 => rng.Next(20), _ => 0 };
            if (wire == 0) RadarFrames.Varint(into, (ulong)rng.NextInt64());
            if (wire == 2) RadarFrames.Varint(into, (ulong)bytes);
            for (; bytes > 0; bytes--) into.Add((byte)rng.Next(256));
        }

        private byte[] Damaged(byte[] frame, ref string what)
        {
            if (frame.Length == 0) return frame;
            var bytes = new List<byte>(frame);
            int at = rng.Next(bytes.Count);
            // Half the hits near the start, where the tags and lengths are.
            if (rng.Next(2) == 0) at = Math.Min(at, rng.Next(24));
            switch (rng.Next(7))
            {
                case 0 or 1:
                    bytes[at] ^= (byte)(1 << rng.Next(8));
                    what += $", bit at {at}";
                    break;
                case 2:
                    bytes.RemoveRange(at, bytes.Count - at);
                    what += $", cut at {at}";
                    break;
                case 3:
                    int gone = Math.Min(rng.Next(1, 12), bytes.Count - at);
                    bytes.RemoveRange(at, gone);
                    what += $", {gone} bytes out at {at}";
                    break;
                case 4:
                    bytes.AddRange(_last!.AsSpan(rng.Next(2) == 0 ? 0 : rng.Next(_last!.Length)));
                    what += ", joined";
                    break;
                case 5:
                    // A varint of 10 bytes (sound up to 64 bits) or longer.
                    byte[] long10 = [.. Enumerable.Repeat((byte)0xff, rng.Next(9, 12)), (byte)rng.Next(3)];
                    bytes.InsertRange(at, long10);
                    what += $", long varint at {at}";
                    break;
                default:
                    bytes[at] = (byte)rng.Next(256);
                    what += $", byte at {at}";
                    break;
            }
            return [.. bytes];
        }
    }

    /// <summary>The wire format read field by field, without the decoder's
    /// shortcuts; throws <see cref="FormatException"/> on a damaged frame.</summary>
    private static class Reference
    {
        public sealed record Spoke(UInt128 Angle, UInt128? Bearing, UInt128 Range, byte[] Data, double? Lat, double? Lon,
            bool TooBig);

        public static List<Spoke>? Read(byte[] frame)
        {
            try
            {
                return [.. Fields(frame).Where(f => f.Number == 2 && f.Wire == 2).Select(f => Read(Fields(f.Bytes)))];
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static Spoke Read(List<Field> fields)
        {
            UInt128? Value(uint number) => fields.LastOrDefault(f => f.Number == number && f.Wire == 0)?.Value;
            byte[]? Payload(uint number, int wire) => fields.LastOrDefault(f => f.Number == number && f.Wire == wire)?.Bytes;
            return new Spoke(Value(1) ?? 0, Value(2), Value(3) ?? 0, Payload(5, 2) ?? [],
                Payload(6, 1) is { } lat ? BinaryPrimitives.ReadDoubleLittleEndian(lat) : null,
                Payload(7, 1) is { } lon ? BinaryPrimitives.ReadDoubleLittleEndian(lon) : null,
                fields.Any(f => f.Number >= 1 && f.Number <= 3 && f.Wire == 0 && f.Value > uint.MaxValue));
        }

        private sealed record Field(UInt128 Number, int Wire, UInt128 Value, byte[] Bytes);

        private static List<Field> Fields(byte[] message)
        {
            var fields = new List<Field>();
            int read = 0;
            byte[] Take(UInt128 count)
            {
                if (count > (uint)(message.Length - read)) throw new FormatException();
                int from = read;
                read += (int)count;
                return message[from..read];
            }
            // Wide enough for the 70 bits ten bytes can hold.
            UInt128 Varint()
            {
                UInt128 value = 0;
                for (int at = 0; at < 10; at++)
                {
                    if (read == message.Length) throw new FormatException();
                    byte b = message[read++];
                    value += (UInt128)(uint)(b & 0x7f) << (7 * at);
                    if (b < 0x80) return value <= ulong.MaxValue ? value : throw new FormatException();
                }
                throw new FormatException();
            }
            while (read < message.Length)
            {
                var tag = Varint();
                int wire = (int)(tag % 8);
                UInt128 value = 0;
                byte[] bytes = [];
                switch (wire)
                {
                    case 0: value = Varint(); break;
                    case 1: bytes = Take(8); break;
                    case 2: bytes = Take(Varint()); break;
                    case 5: bytes = Take(4); break;
                    default: throw new FormatException();
                }
                fields.Add(new Field(tag / 8, wire, value, bytes));
            }
            return fields;
        }
    }

    private sealed class PictureFuzz
    {
        private static readonly int[] SpokeCounts = [1, 2, 7, 63, 64, 65, 128, 360];
        private static readonly int[] Lengths = [0, 3, 4, 50, 197, 200, 256];

        private readonly int _seed;
        private readonly Random _rng;
        private readonly SortedDictionary<string, int> _reached;
        private readonly RecordingLogger<RadarFrameFuzzTests> _log = new();
        private readonly List<string> _actions = [];
        private readonly FrameSource _frames;
        private readonly RadarPolarImage _image;
        private readonly RadarFrameProcessor _processor;
        private readonly int _n, _cells;
        private readonly bool _sparse, _ownLegend;
        // What the rows reported as changed add up to.
        private readonly byte[] _copy;
        private RadarSocketStats _stats;
        private string? _failure;

        // The model: each cell's byte, the spoke count at its last echo, and
        // whether that echo is from before the last KeepAsOld.
        private readonly byte[] _cell;
        private readonly long[] _echoAt;
        private readonly bool[] _old;
        private long _sweep = 10, _lastAngle = -1;
        private int _lastRow = -1;
        private long _range, _wireRange;
        private double _lat = double.NaN, _lon = double.NaN;
        private int _accepted, _rejected;
        private bool _badAngle, _filter;
        // Of each byte value, under the filter as it is now.
        private int[] _rank;

        public PictureFuzz(int seed, SortedDictionary<string, int> reached)
        {
            _seed = seed;
            _reached = reached;
            _rng = new Random(seed);
            _n = SpokeCounts[_rng.Next(SpokeCounts.Length)];
            int length = Lengths[_rng.Next(Lengths.Length)];
            _sparse = _rng.Next(2) == 0;
            _ownLegend = _rng.Next(2) == 0;
            _filter = _rng.Next(3) == 0;
            _image = new RadarPolarImage(_n, length, _sparse, _ownLegend ? RadarPaletteTests.TestLegend() : null, _filter);
            _cells = _image.CellsPerSpoke;
            _processor = new RadarFrameProcessor("r1", _image, 3000, _log);
            _range = 3000;
            _cell = new byte[_n * _cells];
            _echoAt = new long[_cell.Length];
            _old = new bool[_cell.Length];
            _copy = new byte[_cell.Length];
            _rank = Ranks();
            _frames = new FrameSource(_rng, _n, Math.Max(1, length));
            _actions.Add($"{_n} spokes of {length}, sparse {_sparse}, own legend {_ownLegend}, filter {_filter}");
        }

        public string? Run()
        {
            if (_cells != Math.Max(1, _image.CellsPerSpoke)) Fail("no cells");
            for (int step = 0; step < 60 && _failure is null; step++)
            {
                int what = _rng.Next(24);
                try
                {
                    if (what < 15) Frame();
                    else Change(what);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Fail($"threw {ex}");
                }
                if (_failure is null) Compare();
            }
            return _failure;
        }

        private void Frame()
        {
            byte[] frame = _frames.Next(out string what);
            _actions.Add(Describe(what, frame));
            var outcome = _processor.HandleFrame(frame, ref _stats);
            var expected = Paint(Reference.Read(frame));
            if (outcome != expected) Fail($"the frame was {outcome}, expected {expected}");
        }

        private void Change(int what)
        {
            switch (what)
            {
                case 15 or 16:
                    double? heading = _rng.Next(5) switch
                    {
                        0 => null,
                        1 => double.NaN,
                        2 => (_rng.NextDouble() - 0.5) * 1e6,
                        _ => _rng.NextDouble() * Math.Tau,
                    };
                    Note(FormattableString.Invariant($"heading {heading:R}"));
                    _processor.HeadingRad = heading;
                    break;
                case 17:
                    _processor.UseWireBearing = !_processor.UseWireBearing;
                    Note($"wire bearing {_processor.UseWireBearing}");
                    break;
                case 18:
                    _processor.AlignmentSpokes = _rng.Next(-_n, _n + 1);
                    Note($"trim {_processor.AlignmentSpokes}");
                    break;
                case 19:
                    _filter = !_filter;
                    _image.SetClutterFilter(_filter);
                    _rank = Ranks();
                    Note($"filter {_filter}");
                    break;
                case 20:
                    int range = _rng.Next(-1, 4) * 1000;
                    Note($"control range {range}");
                    _processor.SetControlRange(range);
                    if (range > 0 && _wireRange == 0 && range != _range)
                    {
                        _range = range;
                        Clear();
                    }
                    break;
                case 21:
                    Note("reset");
                    _image.Reset();
                    Clear();
                    Reached("reset");
                    break;
                case 22:
                    Note("keep as old");
                    _image.KeepAsOld();
                    ClearOld();
                    for (int i = 0; i < _cell.Length; i++) _old[i] = _cell[i] != 0;
                    if (Array.IndexOf(_old, true) >= 0) Reached("old kept");
                    _sweep += 2;
                    _lastAngle = -1;
                    _lastRow = -1;
                    break;
                default:
                    Note("clear old");
                    _image.ClearOld();
                    ClearOld();
                    break;
            }
        }

        private void Clear()
        {
            Array.Clear(_cell);
            Array.Clear(_old);
            _sweep += 10;
            _lastAngle = -1;
            _lastRow = -1;
        }

        private void ClearOld()
        {
            for (int i = 0; i < _cell.Length; i++)
            {
                if (_old[i] && _cell[i] != 0)
                {
                    _cell[i] = 0;
                    Reached("old cleared");
                }
                _old[i] = false;
            }
        }

        private RadarFrameOutcome Paint(List<Reference.Spoke>? spokes)
        {
            if (spokes is null) return Reached("bad frame", RadarFrameOutcome.BadFrame);
            int? turned = _processor.HeadingRad is double h && double.IsFinite(h)
                ? (int)(((long)Math.Floor(h * _n / Math.Tau + 0.5) % _n + _n) % _n)
                : null;
            bool any = false, painted = false;
            double lat = double.NaN, lon = double.NaN;
            foreach (var s in spokes)
            {
                bool byBearing = s.Bearing is not null && (_processor.UseWireBearing || turned is null);
                string? refused = s.TooBig ? "value past 32 bits"
                    : s.Data.Length == 0 ? "empty data"
                    : s.Angle >= (uint)_n || (byBearing && s.Bearing >= (uint)_n) ? "bad angle"
                    : null;
                if (refused is not null)
                {
                    _rejected++;
                    _badAngle |= refused == "bad angle";
                    Reached(refused);
                    continue;
                }
                _accepted++;
                any = true;
                if (s.Range > 0 && s.Range != (ulong)_wireRange)
                {
                    _wireRange = _range = (long)s.Range;
                    Clear();
                    painted = false;
                    lat = lon = double.NaN;
                    Reached("range changed");
                }
                int angle = (int)s.Angle;
                if (_lastAngle >= 0 && 2 * angle < 2 * _lastAngle - _n) _sweep++;
                _lastAngle = angle;
                if (!byBearing && turned is null)
                {
                    _lastRow = -1;
                    continue;
                }
                if (byBearing) Reached("wire bearing");
                int row = (byBearing ? (int)s.Bearing!.Value : angle + turned!.Value) + _processor.AlignmentSpokes;
                row = (row % _n + _n) % _n;
                PaintRow(row, s.Data, _sweep * _n + angle);
                // A radar sending every other spoke: the rows since the last
                // one, unless that is a real gap.
                if (_sparse && _lastRow >= 0)
                {
                    int gap = (row - _lastRow + _n) % _n;
                    for (int back = 1; back < gap && 32 * gap < _n; back++)
                    {
                        PaintRow((row - back + _n) % _n, s.Data, _sweep * _n + angle);
                        Reached("filled");
                    }
                }
                _lastRow = row;
                painted = true;
                if (s.Lat is double la && s.Lon is double lo)
                {
                    lat = la;
                    lon = lo;
                }
            }
            if (!any) return Reached("refused", RadarFrameOutcome.Refused);
            if (!painted) return Reached("unplaced", RadarFrameOutcome.Unplaced);
            _lat = lat;
            _lon = lon;
            if (!double.IsNaN(lat)) Reached("antenna");
            return Reached("painted", RadarFrameOutcome.Painted);
        }

        private void PaintRow(int row, byte[] data, long at)
        {
            for (int c = 0; c < _cells; c++)
            {
                // The strongest of the bytes this cell spans, at least one.
                int from = (int)((long)c * data.Length / _cells);
                int to = Math.Max(from + 1, (int)((long)(c + 1) * data.Length / _cells));
                byte value = data[from];
                for (int k = from + 1; k < to; k++) if (_rank[data[k]] > _rank[value]) value = data[k];
                int i = row * _cells + c;
                if (_rank[value] > 0)
                {
                    _cell[i] = value;
                    _echoAt[i] = at;
                    _old[i] = false;
                }
                else if (_cell[i] != 0 && at - _echoAt[i] > _n / 2)
                {
                    _cell[i] = 0;
                    Reached("aged out");
                }
            }
        }

        private int[] Ranks() => [.. Enumerable.Range(0, 256).Select(value => Rank((byte)value))];

        // 0 paints nothing. Test legend: 1-2 weak, 5 border, 6 doppler, 7
        // history; fallback: 1-4 weak, 16 border, 17-18 doppler, 19 on history.
        private int Rank(byte value)
        {
            int weak = _ownLegend ? 3 : 5;
            if (value == 0 || (_filter && value < weak)) return 0;
            string kind = _ownLegend
                ? value switch { 5 => "border", 6 => "doppler", 7 => "history", _ => "" }
                : value switch { 16 => "border", 17 or 18 => "doppler", > 18 => "history", _ => "" };
            return kind switch { "border" => 1000, "doppler" => 900, "history" => 1, _ => 2 + value };
        }

        private void Compare()
        {
            if (_processor.Range != _range || _processor.WireRange != _wireRange)
                Fail($"range {_processor.Range} (wire {_processor.WireRange}), expected {_range} ({_wireRange})");
            if (!_processor.AntennaLatitude.Equals(_lat) || !_processor.AntennaLongitude.Equals(_lon))
                Fail(string.Create(CultureInfo.InvariantCulture,
                    $"antenna {_processor.AntennaLatitude} {_processor.AntennaLongitude}, expected {_lat} {_lon}"));
            if (_stats.SpokesAccepted != _accepted || _stats.SpokesRejected != _rejected)
                Fail($"{_stats.SpokesAccepted} spokes taken, {_stats.SpokesRejected} refused, expected {_accepted}, {_rejected}");
            if (_log.Entries.Count != (_badAngle ? 1 : 0)) Fail($"logged {string.Join("; ", _log.Entries)}");
            int differs = _image.Cells.CommonPrefixLength(_cell);
            if (differs < _cell.Length)
                Fail($"cell {differs % _cells} of row {differs / _cells} holds {_image.Cells[differs]}, expected {_cell[differs]}");
            if (_rng.Next(3) == 0) return;
            while (_image.TryTakeDirtyRun(out int first, out int count))
                _image.RowRun(first, count).AsSpan().CopyTo(_copy.AsSpan(first * _cells));
            differs = _copy.AsSpan().CommonPrefixLength(_image.Cells);
            if (differs < _copy.Length) Fail($"row {differs / _cells} changed but was not reported");
        }

        private void Reached(string state) => _reached[state] = _reached.GetValueOrDefault(state) + 1;

        private RadarFrameOutcome Reached(string state, RadarFrameOutcome outcome)
        {
            Reached(state);
            return outcome;
        }

        private void Note(string action) => _actions.Add(action);

        private void Fail(string message) =>
            _failure ??= $"seed 0x{_seed:X}: {message}\nafter:\n  {string.Join("\n  ", _actions)}";
    }

    private sealed class LayerFuzz
    {
        private const double Lat = 54.3233, Lon = 10.1394;
        private const int Spokes = 512, Length = 64;
        private const string Url = "ws://boat.local/signalk/v2/api/vessels/self/radars/r1/spokes";

        private readonly int _seed;
        private readonly Random _rng;
        private readonly SortedDictionary<string, int> _reached;
        private readonly RecordingLogger<RadarFrameFuzzTests> _log = new();
        private readonly List<string> _actions = [];
        private readonly FrameSource _frames;
        private readonly FakeGlBridge _bridge = new();
        private readonly FakeTransport _transport = new();
        private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
        private readonly GlEngineHost _host;
        private readonly GlRadarLayer _layer;
        private FakeConnection? _open;
        private bool _paused;
        private string? _failure;

        public LayerFuzz(int seed, SortedDictionary<string, int> reached)
        {
            _seed = seed;
            _reached = reached;
            _rng = new Random(seed);
            _frames = new FrameSource(_rng, Spokes, Length);
            // Some GPUs hold the picture in two parts.
            _bridge.MaxTextureSizePx = _rng.Next(3) == 0 ? Spokes / 2 : 4096;
            var glyphs = new GlyphAtlas(_bridge, _log);
            _host = new GlEngineHost(_bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                _log, 0, 20, gridPhaseMs: 0, labelMetrics: glyphs,
                labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
            glyphs.Attach(_host);
            _host.Mount("map");
            _host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 14, 0);
            _layer = new GlRadarLayer(_host, glyphs, _log, _transport, _time);
        }

        public async Task<string?> Run()
        {
            _layer.SetBoat(Lat, Lon, 0);
            for (int step = 0; step < 50 && _failure is null; step++)
            {
                try
                {
                    await Step(_rng.Next(30));
                    if (_rng.Next(3) != 0) Check();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Fail($"threw {ex}");
                }
            }
            _layer.Dispose();
            _host.Dispose();
            return _failure;
        }

        private async Task Step(int what)
        {
            if (_layer.Pictures.Count == 0) what = 29;
            if (_transport.Opened.Count > 0 && _transport.Last != _open && !_transport.Last.Closed)
            {
                if (_open is not null) Reached("reconnected");
                _open = _transport.Last;
                _open.Open();
            }
            switch (what)
            {
                case < 14:
                    byte[] frame = _frames.Next(out string damage);
                    _actions.Add(Describe(damage, frame));
                    _open?.Frame(frame);
                    break;
                case 14 or 15:
                    double? lat = _rng.Next(6) switch { 0 => null, 1 => 90, 2 => -89.9, _ => Lat + _rng.NextDouble() * 0.01 };
                    double? lon = lat is null ? null : _rng.Next(4) switch { 0 => 179.9999, 1 => -180, _ => Lon };
                    double? heading = _rng.Next(3) == 0 ? null : _rng.NextDouble() * 7;
                    Note(FormattableString.Invariant($"boat {lat} {lon} {heading}"));
                    _layer.SetBoat(lat, lon, heading);
                    break;
                case 16:
                    double trim = _rng.Next(5) == 0 ? double.NaN : _rng.Next(-200, 200);
                    Note($"trim {trim}");
                    await _layer.SetRadarBearingCorrectionAsync(trim);
                    break;
                case 17:
                    int rings = _rng.Next(-1, 8);
                    Note($"rings {rings}");
                    await _layer.SetRadarRangeRingsAsync(_rng.Next(4) != 0, rings);
                    break;
                case 18:
                    bool filter = _rng.Next(2) == 0;
                    Note($"filter {filter}");
                    await _layer.SetRadarClutterFilterAsync(filter);
                    break;
                case 19:
                    bool bearing = _rng.Next(2) == 0;
                    Note($"wire bearing {bearing}");
                    await _layer.SetRadarUseWireBearingAsync(bearing);
                    break;
                case 20:
                    int range = _rng.Next(4) == 0 ? int.MaxValue : _rng.Next(-1, 5000);
                    Note($"control range {range}");
                    await _layer.UpdateRangeAsync("r1", range);
                    break;
                case 21:
                    int code = _rng.Next(3) switch { 0 => 1000, 1 => 1006, _ => 1011 };
                    Note($"server closes {code}");
                    _open?.CloseFromServer(code);
                    break;
                case 22 or 23:
                    int seconds = _rng.Next(5) == 0 ? 120 : _rng.Next(1, 12);
                    Note($"{seconds} s");
                    _time.Advance(TimeSpan.FromSeconds(seconds));
                    break;
                case 24:
                    bool paused = _paused = !_paused;
                    Note($"paused {paused}");
                    _layer.SetPaused(paused);
                    if (paused) Reached("paused");
                    break;
                case 25:
                    Note("context lost and restored");
                    _bridge.LoseContext();
                    _open?.Frame(_frames.Next(out _));
                    _bridge.RestoreContext();
                    Reached("context lost");
                    break;
                case 26 or 27:
                    double zoom = _rng.NextDouble() * 20, turn = _rng.Next(360);
                    Note(FormattableString.Invariant($"camera zoom {zoom} bearing {turn}"));
                    _host.MoveCamera((cam, _) => cam.JumpTo(cam.Center, zoom, turn), 0);
                    break;
                case 28:
                    Note("stop");
                    await _layer.StopOverlayAsync("r1");
                    Reached("stopped");
                    break;
                default:
                    Note("start");
                    await _layer.StartOverlayAsync(new RadarOverlayStartConfig("r1", Url, Spokes, Length, 1852, null, 0.75,
                        HasSparseSpokes: _rng.Next(2) == 0));
                    break;
            }
        }

        private void Check()
        {
            _bridge.Settle();
            foreach (var (level, message) in _log.Entries)
                if (level >= LogLevel.Error) Fail($"logged {message}");
            foreach (var (id, batch) in _bridge.Batches)
            {
                if (!double.IsFinite(batch.Origin.X) || !double.IsFinite(batch.Origin.Y))
                    Fail($"batch {id} sits at {batch.Origin}");
                // Where the picture's corners and the rings' ends lie; the
                // slots after them hold ids and colours as bits.
                (int stride, int numbers) = batch.Kind switch
                {
                    BatchKind.RadarPolar => (batch.Records.Length, 4),
                    BatchKind.Lines => (LineRecord.Floats, LineRecord.Color),
                    _ => (1, 0),
                };
                for (int i = 0; i < batch.Records.Length; i++)
                    if (i % stride < numbers && !float.IsFinite(batch.Records[i])) Fail($"batch {id} ({batch.Kind}) holds {batch.Records[i]}");
            }
            if (_layer.Pictures.Count == 0)
            {
                if (_bridge.Batches.Values.Any(b => b.Kind == BatchKind.RadarPolar)) Fail("a stopped radar is still drawn");
                return;
            }
            var shown = _layer.Pictures[0];
            bool drawn = _bridge.Batches.ContainsKey(shown.Picture.Value);
            if (!drawn && _layer.BoatLatitude.HasValue) Fail("the picture is missing though the boat's position is known");
            Reached(drawn ? "drawn" : "no fix");
            if (!drawn) return;
            if (shown.RingCount > 0) Reached("rings");
            var onGpu = new List<byte>();
            foreach (var part in shown.Parts) onGpu.AddRange(_bridge.CreatedTextures[part.Id].Bytes);
            if (!onGpu.ToArray().AsSpan(0, shown.Image.Cells.Length).SequenceEqual(shown.Image.Cells))
                Fail("the GPU holds another picture");
            if (shown.Image.Cells.ContainsAnyExcept((byte)0)) Reached("echoes on the GPU");
        }

        private void Reached(string state) => _reached[state] = _reached.GetValueOrDefault(state) + 1;

        private void Note(string action) => _actions.Add(action);

        private void Fail(string message) =>
            _failure ??= $"seed 0x{_seed:X}: {message}\nafter:\n  {string.Join("\n  ", _actions)}";
    }
}
