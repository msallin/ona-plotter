using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// A recorded spoke stream replayed through <see cref="RadarFrameProcessor"/>
/// and <see cref="RadarPolarImage"/> paints the same cells as Ona's JS
/// radar (<c>radarLayer.js</c> composing <c>radarProtobuf.js</c> and
/// <c>radarPaint.js</c>), spoke for spoke: every reset, and every wedge's
/// rows, sequence number, cell colours and winning bytes.
/// <para>Fixtures in <c>fixtures/radar</c>, all written by
/// <c>docker/fake-radar/cellOracle.mjs</c> except the first:</para>
/// <list type="bullet">
/// <item><c>synthetic-sweep.spokes.gz</c>: 4 s of the Docker fake radar's
/// synthetic scene (99 frames, 3266 spokes, 1.6 revolutions at 2048
/// spokes, 512-cell spokes), recorded with
/// <c>scripts/record-radar-spokes.mjs</c>. Its position is the fake-data
/// scene centre, not a boat's.</item>
/// <item><c>synthetic-sweep.{bearing,heading,wire}.oracle.gz</c>: what the
/// JS painted from it under three heading and paint configs.</item>
/// <item><c>synthetic-sweep-edges.spokes.gz</c> and its
/// <c>.edges.oracle.gz</c>: the capture as a sparse radar on a lossy link
/// (every third spoke, five frames missing, the range doubled from frame
/// 60), gaps of exactly n/32 and n/32 - 1 (frames 21 and 31 sent empty),
/// and from frame 70 a history tie and a doppler tie in every spoke (four
/// legend bytes added), under a heading jumping 4 spokes every frame. So
/// sparse-fill wedges, the fill bound, ties, rows painted twice in a sweep
/// (the stamp rule) and a mid-stream reset are covered.</item>
/// </list>
/// <para>The write rule's boundaries are also pinned by unit tests on both
/// sides (<c>radarPaint.test.mjs</c> "write rule" and
/// <see cref="RadarPolarImageTests"/>); the oracle shows they hold on stream
/// data. The node test <c>cellOracle.test.mjs</c> fails when these differ
/// from what the JS paints today. A clutter-filter change mid-stream is
/// not in the oracle: there the C# picture deliberately differs (stored
/// bytes take the new LUT at once, the JS canvas keeps its colours until
/// repainted); <see cref="RadarPolarImageTests"/> pins that.</para>
/// </summary>
public class RadarCaptureOracleTests
{
    internal static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "fixtures", "radar");

    internal sealed record Capture(RadarCapabilities Capabilities, int ControlRange, byte[][] Frames);

    internal sealed record OracleConfig(string Name, double? HeadingRad, double HeadingJitterRad, bool UseWireBearing,
        bool ClutterFilter, bool HasSparseSpokes, double TrimDeg)
    {
        // As cellOracle.mjs: odd frames add the jitter.
        public double? HeadingAt(int frame) => HeadingRad is double h ? h + (frame % 2 == 1 ? HeadingJitterRad : 0) : null;
    }

    private static readonly Lazy<Capture> SyntheticSweep = new(() => LoadCapture("synthetic-sweep.spokes.gz"));
    private static readonly Lazy<Capture> EdgeSweep = new(() => LoadCapture("synthetic-sweep-edges.spokes.gz"));

    internal static Capture CaptureFor(string config) => config == "edges" ? EdgeSweep.Value : SyntheticSweep.Value;

    private static string OracleFile(string config) =>
        config == "edges" ? "synthetic-sweep-edges.edges.oracle.gz" : $"synthetic-sweep.{config}.oracle.gz";

    // The `.spokes` layout (docker/fake-radar/captureFile.mjs): "ONASPOKE",
    // u32 version 1, u32 header length, JSON header, then records of
    // u32 tMs, u32 length, frame bytes; all little-endian.
    private static Capture LoadCapture(string file)
    {
        byte[] bytes = Gunzip(Path.Combine(FixtureDir, file));
        if (Encoding.ASCII.GetString(bytes, 0, 8) != "ONASPOKE") throw new InvalidDataException("not a capture");
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)) != 1) throw new InvalidDataException("capture version");
        int headerLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12));
        using var header = JsonDocument.Parse(bytes.AsMemory(16, headerLength));
        var caps = header.RootElement.GetProperty("capabilities").Deserialize<RadarCapabilities>()
            ?? throw new InvalidDataException("no capabilities");
        int range = header.RootElement.GetProperty("state").GetProperty("controls").GetProperty("range").GetProperty("value").GetInt32();
        var frames = new List<byte[]>();
        int offset = 16 + headerLength;
        while (offset < bytes.Length)
        {
            int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4));
            frames.Add(bytes.AsSpan(offset + 8, length).ToArray());
            offset += 8 + length;
        }
        return new Capture(caps, range, [.. frames]);
    }

    internal static (OracleConfig Config, List<string> Events) LoadOracle(string config)
    {
        string text = Encoding.UTF8.GetString(Gunzip(Path.Combine(FixtureDir, OracleFile(config))));
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var json = JsonDocument.Parse(lines[0][2..]);
        var root = json.RootElement;
        var cfg = new OracleConfig(
            root.GetProperty("name").GetString()!,
            root.GetProperty("headingRad").ValueKind == JsonValueKind.Null ? null : root.GetProperty("headingRad").GetDouble(),
            root.GetProperty("headingJitterRad").GetDouble(),
            root.GetProperty("useWireBearing").GetBoolean(),
            root.GetProperty("clutterFilter").GetBoolean(),
            root.GetProperty("hasSparseSpokes").GetBoolean(),
            root.GetProperty("trimDeg").GetDouble());
        return (cfg, [.. lines.Skip(1)]);
    }

    internal static byte[] Gunzip(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        gzip.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>Records what the image paints in the oracle's line format,
    /// and keeps each wedge's cells for the end-state model.</summary>
    private sealed class OracleRecorder(RadarPolarImage image) : IRadarPaintObserver
    {
        // The visible-byte value of a cell that paints nothing, as the oracle.
        private const ushort NoEcho = 0xffff;

        public readonly List<string> Events = [];
        public readonly List<(int First, int Count, uint Seq, byte[] Cells)?> Writes = [];

        public void Painted(int firstRow, int rowCount, uint sequence, ReadOnlySpan<byte> cells)
        {
            Events.Add(string.Create(CultureInfo.InvariantCulture,
                $"W {firstRow} {rowCount} {sequence} {Fnv1a(cells, colours: true):x8} {Fnv1a(cells, colours: false):x8}"));
            Writes.Add((firstRow, rowCount, sequence, cells.ToArray()));
        }

        public void Reset()
        {
            Events.Add("R");
            Writes.Add(null);
        }

        // FNV-1a 32 over the cells as the oracle hashes them: their colour
        // words (little-endian), or their visible bytes as little-endian
        // uint16 with NoEcho for a cell that paints nothing.
        private uint Fnv1a(ReadOnlySpan<byte> cells, bool colours)
        {
            uint h = 0x811c9dc5;
            Span<byte> value = stackalloc byte[4];
            foreach (byte b in cells)
            {
                uint rgba = image.Palette.Rgba[b];
                int width;
                if (colours)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(value, rgba);
                    width = 4;
                }
                else
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(value, rgba == 0 ? NoEcho : b);
                    width = 2;
                }
                foreach (byte w in value[..width]) h = (h ^ w) * 0x01000193;
            }
            return h;
        }
    }

    private static (RadarPolarImage Image, RadarFrameProcessor Processor) Build(Capture capture, OracleConfig cfg)
    {
        var caps = capture.Capabilities;
        var image = new RadarPolarImage(caps.SpokesPerRevolution, caps.MaxSpokeLength, cfg.HasSparseSpokes, caps.Legend, cfg.ClutterFilter);
        var processor = new RadarFrameProcessor("fake0", image, capture.ControlRange, new RecordingLogger<RadarFrameProcessor>())
        {
            UseWireBearing = cfg.UseWireBearing,
            AlignmentSpokes = RadarSpokeMath.BearingTrimSpokes(cfg.TrimDeg, caps.SpokesPerRevolution),
        };
        return (image, processor);
    }

    private static OracleRecorder Replay(Capture capture, OracleConfig cfg, out RadarPolarImage image, out RadarSocketStats stats)
    {
        var (img, processor) = Build(capture, cfg);
        var recorder = new OracleRecorder(img);
        img.Observer = recorder;
        stats = new RadarSocketStats();
        for (int i = 0; i < capture.Frames.Length; i++)
        {
            processor.HeadingRad = cfg.HeadingAt(i);
            // The edge capture's emptied frames carry no spokes; every other
            // frame paints.
            var expected = capture.Frames[i].Length == 0 ? RadarFrameOutcome.Refused : RadarFrameOutcome.Painted;
            if (processor.HandleFrame(capture.Frames[i], ref stats) != expected)
                throw new InvalidOperationException($"frame {i} did not end {expected}");
        }
        image = img;
        return recorder;
    }

    // The JS names a sparse-fill wedge after the previous spoke by its
    // unwrapped first index (up to spokesPerRevolution); the image wraps it.
    private static string Normalise(string line, int spokes)
    {
        if (!line.StartsWith("W ", StringComparison.Ordinal)) return line;
        string[] f = line.Split(' ');
        int first = int.Parse(f[1], CultureInfo.InvariantCulture) % spokes;
        return $"W {first.ToString(CultureInfo.InvariantCulture)} {f[2]} {f[3]} {f[4]} {f[5]}";
    }

    [Test]
    public async Task TheFixtures_AreTheRecordedSweepAndItsEdgeVariant()
    {
        var capture = SyntheticSweep.Value;
        await Assert.That(capture.Frames.Length).IsEqualTo(99);
        await Assert.That(capture.Capabilities.SpokesPerRevolution).IsEqualTo(2048);
        await Assert.That(capture.Capabilities.MaxSpokeLength).IsEqualTo(512);
        await Assert.That(capture.Capabilities.Legend!.Pixels.Length).IsEqualTo(16);
        await Assert.That(capture.ControlRange).IsEqualTo(3704);
        var decoder = new RadarSpokeDecoder();
        int spokes = 0;
        foreach (var frame in capture.Frames)
        {
            await Assert.That(decoder.Decode(frame)).IsEqualTo(RadarDecodeError.None);
            spokes += decoder.Spokes.Length;
        }
        await Assert.That(spokes).IsEqualTo(3266);
        await Assert.That(EdgeSweep.Value.Frames.Length).IsEqualTo(99 - 5);
    }

    [Test]
    [Arguments("bearing")]   // no own heading: the wire bearing places every spoke
    [Arguments("heading")]   // own heading, clutter filter, sparse fill, -1.3 deg trim
    [Arguments("wire")]      // the helm trusts the wire bearing, +2 deg trim
    [Arguments("edges")]     // sparse fill over gaps, a jumping heading, a range change
    public async Task AReplayedCapture_PaintsTheCellsRadarPaintJsPaints(string config)
    {
        var capture = CaptureFor(config);
        var (cfg, expected) = LoadOracle(config);
        var recorder = Replay(capture, cfg, out _, out var stats);

        int spokes = capture.Capabilities.SpokesPerRevolution;
        var normalised = expected.Select(l => Normalise(l, spokes)).ToList();
        int mismatch = Enumerable.Range(0, Math.Min(normalised.Count, recorder.Events.Count))
            .FirstOrDefault(i => normalised[i] != recorder.Events[i], -1);
        // Empty when they agree; else names the first event that differs.
        string firstDifference = mismatch < 0 ? "" : $"event {mismatch}: JS '{normalised[mismatch]}', C# '{recorder.Events[mismatch]}'";
        await Assert.That(firstDifference).IsEqualTo("");
        await Assert.That(recorder.Events.Count).IsEqualTo(normalised.Count);
        int wedges = recorder.Events.Count(e => e[0] == 'W');
        await Assert.That(wedges).IsEqualTo(config == "edges" ? normalised.Count(e => e[0] == 'W') : 3266);
        await Assert.That(stats.SpokesAccepted).IsEqualTo(wedges);
    }

    [Test]
    public async Task TheEdgeReplay_CoversSparseFillJitterAndAMidStreamReset()
    {
        var (cfg, _) = LoadOracle("edges");
        var recorder = Replay(EdgeSweep.Value, cfg, out _, out _);
        var wedges = recorder.Writes.OfType<(int First, int Count, uint Seq, byte[] Cells)>().ToList();
        await Assert.That(wedges.Count(w => w.Count > 1)).IsGreaterThan(900);
        await Assert.That(recorder.Events.Count(e => e == "R")).IsEqualTo(2);
        // The fill bound: a gap of n/32 - 1 is filled (one 63-row wedge), one
        // of exactly n/32 is not (no wedge reaches 64 rows).
        await Assert.That(wedges.Count(w => w.Count == 2048 / 32 - 1)).IsEqualTo(1);
        await Assert.That(wedges.Max(w => w.Count)).IsEqualTo(2048 / 32 - 1);
        // The ties: cells 10 and 11 hold the earlier byte of each tied pair
        // (17 before 16 for history, 19 before 18 for doppler).
        var tied = wedges.Where(w => w.Cells[10] == 17 && w.Cells[11] == 19).ToList();
        await Assert.That(tied.Count).IsGreaterThan(100);
        await Assert.That(wedges.Any(w => w.Cells[10] == 16 || w.Cells[11] == 18)).IsFalse();
        // Some row is painted twice within half a revolution (the angle
        // only grows within the capture, so sequence numbers do too).
        bool twice = false;
        var rowsSeen = new Dictionary<int, uint>();
        foreach (var w in wedges)
        {
            for (int k = 0; k < w.Count; k++)
            {
                int row = (w.First + k) % 2048;
                if (rowsSeen.TryGetValue(row, out uint seq) && w.Seq - seq <= 1024) twice = true;
                rowsSeen[row] = w.Seq;
            }
        }
        await Assert.That(twice).IsTrue();
    }

    [Test]
    [Arguments("bearing")]
    [Arguments("heading")]
    [Arguments("wire")]
    [Arguments("edges")]
    public async Task TheReplayedPicture_IsEveryWedgeUnderTheStampRule(string config)
    {
        // The end state, restated simply: replay the wedges the image
        // reported into a plain model of the write rule (an echo writes, a
        // byte that paints nothing clears an echo more than half a
        // revolution old to 0) and compare every cell.
        var (cfg, _) = LoadOracle(config);
        var recorder = Replay(CaptureFor(config), cfg, out var image, out _);

        int n = image.Spokes;
        int cells = image.CellsPerSpoke;
        var model = new byte[n * cells];
        var stamp = new long[n * cells];
        var rgba = image.Palette.Rgba.ToArray();
        foreach (var write in recorder.Writes)
        {
            if (write is not { } wedge)
            {
                Array.Clear(model);
                Array.Clear(stamp);
                continue;
            }
            var (first, count, seq, row) = wedge;
            for (int k = 0; k < count; k++)
            {
                int at = (first + k) % n * cells;
                for (int p = 0; p < cells; p++)
                {
                    if (rgba[row[p]] != 0) { model[at + p] = row[p]; stamp[at + p] = seq; }
                    else if (model[at + p] != 0 && seq - stamp[at + p] > n / 2) model[at + p] = 0;
                }
            }
        }
        await Assert.That(image.Cells.SequenceEqual(model)).IsTrue();
        await Assert.That(image.Cells.ContainsAnyExcept((byte)0)).IsTrue();
    }

    [Test]
    public async Task AReplay_AllocatesNothingAfterWarmUp()
    {
        var capture = EdgeSweep.Value;
        var (cfg, _) = LoadOracle("edges");
        var (_, processor) = Build(capture, cfg);
        var stats = new RadarSocketStats();
        byte[][] frames = capture.Frames;
        long allocated = Allocations.MinOf(() =>
        {
            for (int i = 0; i < frames.Length; i++)
            {
                processor.HeadingRad = cfg.HeadingAt(i);
                processor.HandleFrame(frames[i], ref stats);
            }
        }, warmUp: 30);
        await Assert.That(allocated).IsEqualTo(0L);
    }
}
