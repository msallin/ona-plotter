using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Radar.RadarFrames;
using static OnaPlotter.Tests.Engine.Radar.RadarPaletteTests;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// <see cref="RadarPolarImage"/>: the paint rules on rows and cells
/// (placement, cell reduction, the stamp rule, sparse fill, reset), plus
/// the dirty rows a renderer uploads. The capture replay
/// (<see cref="RadarCaptureOracleTests"/>) checks the same rules against
/// what a reference painter made of recorded spokes.
/// <para>Default geometry: 64 spokes, maxSpokeLength 16, so 4 cells per
/// row; row 16 is east, 32 south, 48 west with heading 0.</para>
/// </summary>
public class RadarPolarImageTests
{
    private static RadarPolarImage Image(int spokes = 64, int maxSpokeLength = 16, bool sparse = false, bool clutterFilter = false)
        => new(spokes, maxSpokeLength, sparse, TestLegend(), clutterFilter);

    // Heading in radians, turned into the per-frame offset as the processor does.
    private static bool Paint(RadarPolarImage image, uint angle, byte[] data, double? heading = 0, uint? bearing = null,
        bool useWireBearing = false)
        => image.PaintSpoke(angle, bearing, data, RadarSpokeMath.HeadingOffset(heading, image.Spokes), useWireBearing);

    private static int LitRows(RadarPolarImage image)
    {
        int n = 0;
        for (int r = 0; r < image.Spokes; r++)
            if (image.Row(r).ContainsAnyExcept((byte)0)) n++;
        return n;
    }

    private static uint Colour(RadarPolarImage image, int row, int cell) => image.Palette.Rgba[image.Row(row)[cell]];

    // --- Geometry ---------------------------------------------------------

    [Test]
    [Arguments(0, 1)]
    [Arguments(3, 1)]
    [Arguments(4, 1)]
    [Arguments(16, 4)]
    [Arguments(18, 4)]           // 4.5 rounds down
    [Arguments(512, 128)]
    [Arguments(1024, 256)]
    public async Task CellsFor_IsAQuarterOfTheSpoke_AtLeastOne(int maxSpokeLength, int cells)
    {
        await Assert.That(RadarPolarImage.CellsFor(maxSpokeLength)).IsEqualTo(cells);
    }

    [Test]
    public async Task AShortSpoke_PaintsItsLastCellAtTheRim()
    {
        // A provider sending 8 of 16 cells: the echo in its last cell sits
        // at the range's rim, not at 8/16 of it.
        var image = Image();
        Paint(image, 16, Cells(8, (7, 4)));
        await Assert.That(image.Row(16).ToArray()).IsEquivalentTo(new byte[] { 0, 0, 0, 4 }, CollectionOrdering.Matching);
        Paint(image, 48, Cells(16, (15, 4)));
        await Assert.That(image.Row(48)[3]).IsEqualTo((byte)4);
        await Assert.That(LitRows(image)).IsEqualTo(2);
    }

    [Test]
    public async Task AnOddMaxSpokeLength_StillPaintsTheOutermostCells()
    {
        var image = Image(maxSpokeLength: 18);
        Paint(image, 16, Cells(18, (17, 4)));
        await Assert.That(image.Row(16)[3]).IsEqualTo((byte)4);
    }

    [Test]
    [Arguments(107, 107)]
    [Arguments(811, 811)]
    public async Task EveryCellOfASpoke_ReachesThePicture_AtAnyLength(int maxSpokeLength, int length)
    {
        // An echo in one cell of the spoke at a time, out to the rim.
        var image = Image(length, maxSpokeLength);
        for (int i = 0; i < length; i++) Paint(image, (uint)i, Cells(length, (i, 4)));
        await Assert.That(LitRows(image)).IsEqualTo(length);
        await Assert.That(image.Row(length - 1)[^1]).IsEqualTo((byte)4);
    }

    [Test]
    public async Task SameRangeSpokesOfDifferentLengths_ShareOnePicture()
    {
        var image = Image();
        Paint(image, 16, Cells(16, (15, 4)));
        Paint(image, 48, Cells(8, (7, 4)));
        Paint(image, 32, Cells(16, (15, 4)));
        await Assert.That(LitRows(image)).IsEqualTo(3);
        await Assert.That(image.Row(16)[3]).IsEqualTo((byte)4);
    }

    // --- Cell reduction -------------------------------------------------

    [Test]
    public async Task CellsSharingOneCell_ReduceByPriority_SoSmallEchoesSurvive()
    {
        // 32 bytes into 8 cells, 4 bytes each.
        var image = Image(maxSpokeLength: 32);
        Paint(image, 16, Cells(32,
            (4, 4), (5, 4), (6, 4),           // a 3-cell echo
            (8, 1), (9, 4), (10, 2),          // weak, strong, weak
            (12, 4), (13, 5), (14, 4),        // a target border inside a return
            (16, 7), (17, 1)));               // history loses to a live return
        await Assert.That(Colour(image, 16, 1)).IsEqualTo(Red);
        await Assert.That(Colour(image, 16, 2)).IsEqualTo(Red);
        await Assert.That(Colour(image, 16, 3)).IsEqualTo(White);
        await Assert.That(Colour(image, 16, 4)).IsEqualTo(Blue);
        await Assert.That(image.Row(16).ToArray()).IsEquivalentTo(new byte[] { 0, 4, 4, 5, 1, 0, 0, 0 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task OfTwoStrongReturns_TheStrongerWins_AtAnyLegendSize()
    {
        var pixels = new List<LegendPixel> { Px("normal", 0, 0, 0, 0) };
        for (int i = 1; i < 256; i++) pixels.Add(i == 255 ? Px("normal", 0xff, 0, 0, 0xff) : Px("normal", 0, 0xff, 0, 0xff));
        var image = new RadarPolarImage(64, 32, false, new RadarLegend { Pixels = [.. pixels] }, false);
        Paint(image, 16, Cells(32, (4, 197), (5, 255)));
        await Assert.That(Colour(image, 16, 1)).IsEqualTo(Red);
    }

    [Test]
    public async Task ATie_KeepsTheFirstCell()
    {
        // Two bytes 2: equal priority, the first wins (strict >).
        var image = Image(maxSpokeLength: 32);
        Paint(image, 16, Cells(32, (4, 2), (5, 2)));
        await Assert.That(image.Row(16)[1]).IsEqualTo((byte)2);
    }

    [Test]
    public async Task APriorityTie_GoesToTheEarlierByte_ForHistoryAndForDoppler()
    {
        // Bytes 1/2 history, 3/4 doppler: one priority per pair, two
        // colours each.
        var legend = new RadarLegend
        {
            Pixels =
            [
                Px("normal", 0, 0, 0, 0),
                Px("history", 0x10, 0x10, 0x10, 0xff),
                Px("history", 0x20, 0x20, 0x20, 0xff),
                Px("dopplerApproaching", 0xff, 0xff, 0, 0xff),
                Px("dopplerReceding", 0, 0xff, 0xff, 0xff),
            ],
        };
        var image = new RadarPolarImage(64, 32, false, legend, false);
        Paint(image, 16, Cells(32, (4, 2), (5, 1), (8, 4), (9, 3)));
        await Assert.That(image.Row(16)[1]).IsEqualTo((byte)2);
        await Assert.That(image.Row(16)[2]).IsEqualTo((byte)4);
    }

    [Test]
    public async Task AZeroAlphaByte_PaintsNothing_AndNeverWinsACell()
    {
        var legend = new RadarLegend
        {
            Pixels = [Px("normal", 0, 0, 0, 0), Px("normal", 0xff, 0, 0, 0), Px("normal", 0, 0, 0xff, 0xff)],
        };
        var image = new RadarPolarImage(64, 32, false, legend, false);
        Paint(image, 16, Cells(32, (4, 1), (5, 1), (6, 1), (7, 1), (8, 1), (9, 2)));
        await Assert.That(image.Row(16)[1]).IsEqualTo((byte)0);
        await Assert.That(image.Row(16)[2]).IsEqualTo((byte)2);
    }

    [Test]
    public async Task AllCellsPaintingNothing_KeepTheFirstByte()
    {
        // With the filter on, weak bytes rank 0; the first one stands for
        // the cell and paints transparent.
        var image = Image(maxSpokeLength: 32, clutterFilter: true);
        Paint(image, 16, Cells(32, (4, 1), (5, 2)));
        await Assert.That(image.Row(16)[1]).IsEqualTo((byte)0);
        await Assert.That(Colour(image, 16, 1)).IsEqualTo(0u);
    }

    [Test]
    public async Task ASpokeLongerThanTheRow_SpreadsOverEveryCell()
    {
        // 10 bytes into 4 cells: 2.5 per cell -> [0,2), [2,5), [5,7), [7,10).
        var image = Image();
        Paint(image, 16, [4, 0, 0, 0, 3, 0, 3, 0, 0, 1]);
        await Assert.That(image.Row(16).ToArray()).IsEquivalentTo(new byte[] { 4, 3, 3, 1 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ASpokeShorterThanTheRow_RepeatsItsCells()
    {
        // 2 bytes into 4 cells: each byte covers two.
        var image = Image();
        Paint(image, 16, [3, 4]);
        await Assert.That(image.Row(16).ToArray()).IsEquivalentTo(new byte[] { 3, 3, 4, 4 }, CollectionOrdering.Matching);
    }

    // --- Placement ------------------------------------------------------

    [Test]
    public async Task Placement_FollowsComputeSpokeIndex()
    {
        var image = Image();
        await Assert.That(Paint(image, 0, Cells(16, (15, 4)), heading: Math.PI / 2, bearing: 0)).IsTrue();
        await Assert.That(image.Row(16)[3]).IsEqualTo((byte)4);       // own heading wins
        Paint(image, 0, Cells(16, (15, 4)), heading: Math.PI / 2, bearing: 32, useWireBearing: true);
        await Assert.That(image.Row(32)[3]).IsEqualTo((byte)4);       // trusted bearing
        await Assert.That(LitRows(image)).IsEqualTo(2);
    }

    [Test]
    public async Task ASpokeWithoutAPlace_PaintsNothing_AndDropsTheSparseAnchor()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        Paint(image, 0, Full(512, 4));
        await Assert.That(Paint(image, 4, Full(512, 4), heading: null)).IsFalse();
        Paint(image, 8, Full(512, 4));
        await Assert.That(image.Row(8)[0]).IsEqualTo((byte)4);
        await Assert.That(image.Row(4)[0]).IsEqualTo((byte)0);       // no fill back across the skipped spoke
        await Assert.That(LitRows(image)).IsEqualTo(2);
    }

    [Test]
    [Arguments(10)]
    [Arguments(-10)]
    [Arguments(30)]
    [Arguments(-30)]
    public async Task UnderWay_ATargetIsShownOnce_WhereverTheSweepIs(double cellsPerSweep)
    {
        // A target over the ground 40 cells north, the boat passing it east- or westward:
        // for a while the new spokes and the old ones reach round the same place.
        const int spokes = 512, cells = 64, radius = 2;
        var image = Image(spokes: spokes, maxSpokeLength: cells * 4, sparse: false);
        double boatX = -cellsPerSweep;
        int shown = 0;
        for (int s = 0; s < 3 * spokes; s++)
        {
            double turn = 2 * Math.PI * (s % spokes) / spokes;
            var data = new byte[cells * 4];
            for (int c = 0; c < data.Length; c++)
            {
                double r = (c + 0.5) / 4, x = boatX + r * Math.Sin(turn), y = -r * Math.Cos(turn);
                if (Math.Sqrt(x * x + (y + 40) * (y + 40)) <= radius) data[c] = 4;
            }
            Paint(image, (uint)(s % spokes), data);
            image.MoveAntenna(cellsPerSweep / spokes, 0);
            boatX += cellsPerSweep / spokes;
            if (s < spokes || s % 53 != 0) continue;
            for (int py = -cells; py < cells; py++)
            {
                for (int px = -cells; px < cells; px++)
                {
                    double x = px + 0.5, y = py + 0.5;
                    int cell = RadarPolarSampler.CellAt(image.Origins.Texels, spokes, cells, 0, x, y);
                    if (cell < 0 || image.Cells[cell] == 0) continue;
                    double off = Math.Sqrt((x + boatX) * (x + boatX) + (y + 40) * (y + 40));
                    if (off > radius + 2) throw new InvalidOperationException($"spoke {s}: an echo {off:0.0} cells from the target");
                    shown++;
                }
            }
        }
        await Assert.That(shown).IsGreaterThan(150);
    }

    [Test]
    [Arguments(60, 1)]    // fast: the search needs its rounds
    [Arguments(10, 2)]    // every second spoke sent
    public async Task UnderWay_WhatASpokeSawIsShown_WithoutHoles(double cellsPerSweep, int step)
    {
        // Echoes everywhere: a place away from the sweep line, and from the
        // boat, where a spoke is thinner than the origins' steps, has a hole
        // only where the search went astray (at 60 cells a sweep one in 70).
        const int spokes = 512, cells = 64;
        var image = Image(spokes: spokes, maxSpokeLength: cells * 4, sparse: false);
        for (int s = 0; s < 4 * spokes; s++)
        {
            if (s % step == 0) Paint(image, (uint)(s % spokes), Full(cells * 4, 4));
            image.MoveAntenna(cellsPerSweep / spokes, 0);
        }
        int seen = 0, shown = 0;
        for (int row = spokes / 8; row < spokes * 7 / 8; row += step)
        {
            var (ox, oy) = image.Origins.Of(row);
            double turn = 2 * Math.PI * row / spokes;
            for (int c = 16; c < cells; c++)
            {
                double x = ox + (c + 0.5) * Math.Sin(turn), y = oy - (c + 0.5) * Math.Cos(turn);
                if (Math.Abs(Math.Atan2(x, -y)) < Math.PI / 4) continue;
                seen++;
                int cell = RadarPolarSampler.CellAt(image.Origins.Texels, spokes, cells, 0, x, y);
                if (cell >= 0 && image.Cells[cell] != 0) shown++;
            }
        }
        await Assert.That((double)shown / seen).IsGreaterThan(0.98);
    }

    [Test]
    public async Task ARowSkippedForTwoRevolutions_LosesItsEchoes()
    {
        // Every second spoke; then the boat turns by one, and the even rows
        // get no more spokes.
        const int spokes = 128;
        var image = Image(spokes: spokes, maxSpokeLength: 16, sparse: false);
        void Sweep(uint first)
        {
            for (uint s = first; s < spokes; s += 2) Paint(image, s, Full(16, 4));
        }
        Sweep(0);
        Sweep(1);
        await Assert.That(image.Row(10)[0]).IsNotEqualTo((byte)0);
        Sweep(1);
        await Assert.That(image.Row(10)[0]).IsEqualTo((byte)0);
        await Assert.That(image.Row(11)[0]).IsNotEqualTo((byte)0);
    }

    [Test]
    public async Task OldEchoesCleared_NoLongerWidenThePicture()
    {
        var image = Image(spokes: 64, maxSpokeLength: 256, sparse: false);
        Paint(image, 0, Full(256, 4));
        image.MoveAntenna(5, 0);
        await Assert.That(image.Origins.MaxOffsetCells).IsEqualTo(5);
        image.KeepAsOld();
        image.ClearOld();
        image.MoveAntenna(5, 0);
        await Assert.That(image.Origins.MaxOffsetCells).IsEqualTo(0);
    }

    [Test]
    public async Task AnUnsupportedGeometry_IsATypedRefusal()
    {
        // The spoke checks are the frame processor's (RadarFrameProcessorTests);
        // the picture's own refusal is its geometry.
        await Assert.That(() => new RadarPolarImage(0, 16, false, null, false)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new RadarPolarImage(64, -1, false, null, false)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(RadarPolarImage.IsSupported(0, 16)).IsFalse();
        await Assert.That(RadarPolarImage.IsSupported(64, -1)).IsFalse();
        await Assert.That(RadarPolarImage.IsSupported(1, 0)).IsTrue();
        await Assert.That(RadarPolarImage.TryCreate(0, 16, false, null, false, out var none)).IsFalse();
        await Assert.That(none).IsNull();
        await Assert.That(RadarPolarImage.TryCreate(64, 16, true, TestLegend(), false, out var image)).IsTrue();
        await Assert.That(image!.CellsPerSpoke).IsEqualTo(4);
    }

    [Test]
    public async Task TryCreate_RefusesTheRadarPastTheLimit_WithoutThrowing()
    {
        int tooMany = RadarOverlayLimits.MaxSpokesPerRevolution + 1;
        await Assert.That(RadarPolarImage.IsSupported(tooMany, RadarOverlayLimits.MaxSpokeLength)).IsFalse();
        await Assert.That(RadarPolarImage.TryCreate(tooMany, RadarOverlayLimits.MaxSpokeLength, false, null, false, out var none)).IsFalse();
        await Assert.That(none).IsNull();
        await Assert.That(RadarPolarImage.IsSupported(1, RadarOverlayLimits.MaxSpokeLength + 1)).IsFalse();
        await Assert.That(RadarPolarImage.IsSupported(RadarOverlayLimits.MaxSpokesPerRevolution, RadarOverlayLimits.MaxSpokeLength)).IsTrue();
    }

    [Test]
    public async Task RowRun_IsAViewOfThePicturesRows_ForAZeroCopyUpload()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        Paint(image, 1020, Full(512, 4));
        Paint(image, 4, Full(512, 4));
        int runs = 0;
        while (image.TryTakeDirtyRun(out int first, out int count))
        {
            var run = image.RowRun(first, count);
            await Assert.That(run.Count).IsEqualTo(count * image.CellsPerSpoke);
            await Assert.That(run.Offset).IsEqualTo(first * image.CellsPerSpoke);
            await Assert.That(run.AsSpan().SequenceEqual(image.Cells.Slice(first * image.CellsPerSpoke, count * image.CellsPerSpoke))).IsTrue();
            runs++;
        }
        await Assert.That(runs).IsEqualTo(2);
        // One array behind every run: nothing is copied.
        await Assert.That(image.RowRun(0, 1).Array).IsSameReferenceAs(image.RowRun(1023, 1).Array);
        await Assert.That(image.RowRun(0, 0).Count).IsEqualTo(0);
        await Assert.That(() => image.RowRun(1023, 2)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => image.RowRun(-1, 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => image.RowRun(0, -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(32, true)]    // exactly half a revolution old: kept
    [Arguments(33, false)]   // one spoke more: cleared
    public async Task TheStampBoundary_IsHalfARevolution(int age, bool kept)
    {
        // Row 16 holds an echo stamped at seq 80 (angle 16, revolution 1). A
        // later no-echo spoke lands on the same row under a heading offset:
        // angle 16 + age at offset -age keeps the row. The stamp rule
        // `seq - stamp <= spokes / 2` keeps it at an age of exactly 32.
        var image = Image();
        Paint(image, 16, Full(16, 4));
        int offset = (64 - age) % 64;
        image.PaintSpoke((uint)(16 + age), null, Cells(16), offset, false);
        await Assert.That(image.Row(16)[0]).IsEqualTo(kept ? (byte)4 : (byte)0);
    }

    [Test]
    public async Task AbsurdCapabilities_AreRefused_NotOverflowed()
    {
        // 65536 x 65536 cells is 2^32: an int product would wrap to 0.
        await Assert.That(() => new RadarPolarImage(65536, 4 * 65536, false, null, false)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new RadarPolarImage(int.MaxValue, 0, false, null, false)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new RadarPolarImage(RadarOverlayLimits.MaxSpokesPerRevolution + 1, RadarOverlayLimits.MaxSpokeLength, false, null, false))
            .Throws<ArgumentOutOfRangeException>();
        // The overlay limits' largest radar is accepted: 8192 x 1024 cells.
        var atLimit = new RadarPolarImage(RadarOverlayLimits.MaxSpokesPerRevolution, RadarOverlayLimits.MaxSpokeLength, false, null, false);
        await Assert.That(atLimit.Cells.Length).IsEqualTo(8192 * 1024);
        // Real radars: Furuno 8192 sparse spokes, Navico 2048 x 1024.
        await Assert.That(new RadarPolarImage(8192, 883, true, null, false).CellsPerSpoke).IsEqualTo(220);
        await Assert.That(new RadarPolarImage(2048, 1024, false, null, false).Cells.Length).IsEqualTo(2048 * 256);
    }

    // --- The stamp rule ---------------------------------------------------

    // Heading one spoke short of north: angle a paints row a - 1.
    private const double OneSpokeBack = 2 * Math.PI - 2 * Math.PI / 64;

    [Test]
    public async Task ANoEchoSpokeOnTheSameRowInTheSameSweep_KeepsTheEcho_TheNextSweepClearsIt()
    {
        // Heading jitter puts angles 16 and 17 on one row.
        var image = Image();
        Paint(image, 16, Full(16, 4));
        Paint(image, 17, Cells(16), heading: OneSpokeBack);
        await Assert.That(image.Row(16).ToArray()).IsEquivalentTo(new byte[] { 4, 4, 4, 4 }, CollectionOrdering.Matching);
        // The wire angle wraps (60 -> 16): a new revolution, zeros clear.
        Paint(image, 60, Cells(16));
        Paint(image, 16, Cells(16));
        await Assert.That(LitRows(image)).IsEqualTo(0);
    }

    [Test]
    public async Task ANoEchoSpokeAtTheBowSeam_KeepsTheEchoOfTheSpokeBeforeIt()
    {
        // Angle 0 starts a new revolution but is one spoke after 63.
        var image = Image();
        Paint(image, 62, Full(16, 4));
        Paint(image, 63, Full(16, 4));
        Paint(image, 0, Cells(16), heading: OneSpokeBack);                 // row 63
        await Assert.That(image.Row(63)[0]).IsEqualTo((byte)4);
        // Half a revolution on, the same row clears.
        Paint(image, 40, Cells(16));
        Paint(image, 62, Cells(16));
        Paint(image, 63, Cells(16));
        await Assert.That(LitRows(image)).IsEqualTo(0);
    }

    [Test]
    public async Task AnAngleSteppingBackWithinASweep_KeepsTheNewerEcho()
    {
        // Angle 20 then 19 at heading +1: both on row 20; the later spoke's
        // sequence number is lower than the stamp. Unsigned arithmetic
        // would read the echo as ancient and clear it.
        var image = Image();
        Paint(image, 20, Full(16, 4));
        Paint(image, 19, Cells(16), heading: 2 * Math.PI / 64);
        await Assert.That(image.Row(20)[0]).IsEqualTo((byte)4);
    }

    [Test]
    public async Task TheSequence_StartsOverBeforeTheStampOverflows()
    {
        var image = Image();
        Paint(image, 50, Cells(16));
        image.Sweep = (uint)(Math.Pow(2, 32) / 64 - 1);
        Paint(image, 60, Cells(16, (15, 4)));
        await Assert.That(LitRows(image)).IsEqualTo(1);
        Paint(image, 16, Cells(16));
        await Assert.That(image.Sweep).IsEqualTo(1u);
        // The echo stamped with a huge sequence number still clears one
        // revolution on.
        Paint(image, 60, Cells(16));
        await Assert.That(LitRows(image)).IsEqualTo(0);
    }

    [Test]
    public async Task TheSequence_RunsToTheLastStampThatFits()
    {
        // 255 spokes divide 2^32 - 1: revolution 16843008 ends on the last stamp.
        var image = Image(spokes: 255);
        image.Sweep = 16843007;
        Paint(image, 200, Cells(16));
        Paint(image, 10, Cells(16));
        await Assert.That(image.Sweep).IsEqualTo(16843008u);
    }

    [Test]
    public async Task SpokesSkipped_WidenNoPicture_AndOnesWithEchoesKeepTheirPlace()
    {
        // At 128 spokes one spoke jumped is a gap the next brings along.
        var image = Image(spokes: 128);
        Paint(image, 1, Full(16, 4));
        image.MoveAntenna(2, 0);
        // Row 1 is jumped over: its echoes stay where they were sent from.
        Paint(image, 0, Cells(16));
        Paint(image, 2, Cells(16));
        await Assert.That(image.Origins.Of(1)).IsEqualTo((-2.0, 0.0));

        var water = Image(spokes: 128);
        Paint(water, 0, Cells(16));
        Paint(water, 2, Cells(16));
        water.MoveAntenna(2, 0);
        await Assert.That(water.Origins.MaxOffsetCells).IsEqualTo(0);
    }

    // --- A kept picture ---------------------------------------------------

    [Test]
    [Arguments(0u)]
    // The step meets the overflow at the keep, or at the wrap after it.
    [Arguments((uint)((1L << 32) / 64 - 2))]
    [Arguments((uint)((1L << 32) / 64 - 4))]
    public async Task ClearOld_TakesWhatNoSpokeRepaintedSinceTheKeep(uint sweep)
    {
        var image = Image();
        if (sweep > 0) image.Sweep = sweep;
        Paint(image, 16, Full(16, 4));
        Paint(image, 20, Full(16, 4));
        Paint(image, 24, Full(16, 4));
        image.KeepAsOld();
        await Assert.That(LitRows(image)).IsEqualTo(3);

        // One spoke on by its angle, a pause later: no echo keeps the old one.
        Paint(image, 20, Cells(16, (15, 4)));
        await Assert.That(image.Row(20).ToArray()).IsEquivalentTo(new byte[] { 0, 0, 0, 4 }, CollectionOrdering.Matching);
        Paint(image, 60, Cells(16));
        Paint(image, 16, Full(16, 4));
        while (image.TryTakeDirtyRun(out _, out _)) { }

        image.ClearOld();
        await Assert.That(image.Row(24).ContainsAnyExcept((byte)0)).IsFalse();
        await Assert.That(image.Row(16)[0]).IsEqualTo((byte)4);
        await Assert.That(image.TryTakeDirtyRun(out int first, out _)).IsTrue();
        await Assert.That(first).IsGreaterThanOrEqualTo(20);

        int lit = LitRows(image);
        image.ClearOld();
        await Assert.That(LitRows(image)).IsEqualTo(lit);
    }

    [Test]
    public async Task KeptTwice_AnEchoNoSpokeRepainted_Goes()
    {
        var image = Image();
        Paint(image, 16, Full(16, 4));
        image.KeepAsOld();
        Paint(image, 20, Full(16, 4));
        image.KeepAsOld();
        await Assert.That(LitRows(image)).IsEqualTo(1);
        await Assert.That(image.Row(20)[0]).IsEqualTo((byte)4);
    }

    [Test]
    public async Task ASparseRadar_FillsNoGapFromBeforeTheKeep()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        Paint(image, 0, Full(512, 4));
        image.KeepAsOld();
        Paint(image, 8, Full(512, 4));
        await Assert.That(LitRows(image)).IsEqualTo(2);
    }

    // --- Sparse fill (1024 spokes, gap cap 32) -------------------------

    [Test]
    public async Task ASparseRadar_FillsTheGapBetweenTwoSpokes()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        Paint(image, 0, Full(512, 4));
        Paint(image, 8, Full(512, 4));
        for (int r = 0; r <= 8; r++) await Assert.That(image.Row(r)[0]).IsEqualTo((byte)4);
        await Assert.That(image.Row(9)[0]).IsEqualTo((byte)0);
    }

    [Test]
    public async Task SparseFill_SkipsAGapOf1Over32RevolutionOrMore()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        Paint(image, 0, Full(512, 4));
        Paint(image, 32, Full(512, 4));
        await Assert.That(image.Row(16)[0]).IsEqualTo((byte)0);
        Paint(image, 33, Full(512, 4));
        Paint(image, 64, Full(512, 4));
        await Assert.That(image.Row(48)[0]).IsEqualTo((byte)4);          // a 31-spoke gap is filled
        // Rows 0, 32, 33 (a gap of 1 needs no fill) and 34..64.
        await Assert.That(LitRows(image)).IsEqualTo(3 + 31);
    }

    [Test]
    public async Task SparseFill_BridgesTheWrapToSpoke0()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        Paint(image, 1020, Full(512, 4));
        Paint(image, 4, Full(512, 4));
        foreach (int r in new[] { 1021, 1023, 0, 3, 4 }) await Assert.That(image.Row(r)[0]).IsEqualTo((byte)4);
        await Assert.That(LitRows(image)).IsEqualTo(9);
    }

    [Test]
    public async Task ADenseRadar_NeverFills()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512);
        Paint(image, 0, Full(512, 4));
        Paint(image, 8, Full(512, 4));
        await Assert.That(LitRows(image)).IsEqualTo(2);
    }

    [Test]
    public async Task AFullSweep_LeavesNoEmptyRow()
    {
        var image = Image(maxSpokeLength: 128);
        for (uint a = 0; a < 64; a++) Paint(image, a, Full(128, 4));
        await Assert.That(LitRows(image)).IsEqualTo(64);
        await Assert.That(image.Cells.ContainsAnyExcept((byte)4)).IsFalse();
    }

    // --- Dirty rows and reset -----------------------------------------

    [Test]
    public async Task DirtyRuns_ComeOncePerChange_LowestFirst()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        await Assert.That(image.HasDirtyRows).IsFalse();
        Paint(image, 1020, Full(512, 4));
        Paint(image, 4, Full(512, 4));
        await Assert.That(image.HasDirtyRows).IsTrue();
        // The wedge across north: rows 0..4, then 1020..1023.
        await Assert.That(image.TryTakeDirtyRun(out int first, out int count)).IsTrue();
        await Assert.That((first, count)).IsEqualTo((0, 5));
        await Assert.That(image.TryTakeDirtyRun(out first, out count)).IsTrue();
        await Assert.That((first, count)).IsEqualTo((1020, 4));
        await Assert.That(image.TryTakeDirtyRun(out _, out _)).IsFalse();
        await Assert.That(image.HasDirtyRows).IsFalse();
    }

    [Test]
    public async Task ARunAcrossAWordBoundary_IsOneRun()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        Paint(image, 60, Full(512, 4));
        Paint(image, 70, Full(512, 4));
        await Assert.That(image.TryTakeDirtyRun(out int first, out int count)).IsTrue();
        await Assert.That((first, count)).IsEqualTo((60, 11));
    }

    [Test]
    public async Task AnUnchangedRow_IsNotDirty()
    {
        // Open water repainted the same costs no upload.
        var image = Image();
        Paint(image, 16, Cells(16, (15, 4)));
        while (image.TryTakeDirtyRun(out _, out _)) { }
        Paint(image, 60, Cells(16));
        Paint(image, 16, Cells(16, (15, 4)));
        Paint(image, 17, Cells(16));
        await Assert.That(image.HasDirtyRows).IsFalse();
    }

    [Test]
    public async Task Reset_BlanksEverything_AndDirtiesOnlyRowsThatHeldSomething()
    {
        var image = Image();
        Paint(image, 16, Cells(16, (15, 4)));
        Paint(image, 20, Cells(16, (0, 1)));
        while (image.TryTakeDirtyRun(out _, out _)) { }
        image.Reset();
        await Assert.That(image.Cells.ContainsAnyExcept((byte)0)).IsFalse();
        await Assert.That(image.TryTakeDirtyRun(out int first, out int count)).IsTrue();
        await Assert.That((first, count)).IsEqualTo((16, 1));
        await Assert.That(image.TryTakeDirtyRun(out first, out count)).IsTrue();
        await Assert.That((first, count)).IsEqualTo((20, 1));
        await Assert.That(image.TryTakeDirtyRun(out _, out _)).IsFalse();
    }

    [Test]
    public async Task Reset_ForgetsTheRevolutionAndTheSparseAnchor()
    {
        var image = Image(spokes: 1024, maxSpokeLength: 512, sparse: true);
        Paint(image, 0, Full(512, 4));
        image.Reset();
        Paint(image, 8, Full(512, 4));
        await Assert.That(LitRows(image)).IsEqualTo(1);
        await Assert.That(image.Sweep).IsEqualTo(1u);
    }

    [Test]
    public async Task TheTakenRows_AlwaysMirrorTheCells()
    {
        // A renderer that uploads only the dirty runs must end up with the
        // whole picture: a seeded walk over three revolutions with jitter,
        // sparse fill, misses and resets.
        var image = Image(spokes: 128, maxSpokeLength: 64, sparse: true);
        var texture = new byte[image.Cells.Length];
        var rnd = new Random(3);
        for (int rev = 0; rev < 3; rev++)
        {
            for (uint a = 0; a < 128; a += (uint)(1 + rnd.Next(3)))
            {
                var d = new byte[64];
                for (int c = 0; c < 64; c++) if (rnd.NextDouble() < 0.2) d[c] = (byte)rnd.Next(8);
                double? heading = rnd.NextDouble() < 0.05 ? null : rnd.Next(3) * 2 * Math.PI / 128;
                Paint(image, a, d, heading);
                if (rnd.NextDouble() < 0.01) image.Reset();
                while (image.TryTakeDirtyRun(out int first, out int count))
                {
                    int cells = image.CellsPerSpoke;
                    image.Cells.Slice(first * cells, count * cells).CopyTo(texture.AsSpan(first * cells));
                }
                await Assert.That(texture.AsSpan().SequenceEqual(image.Cells)).IsTrue();
            }
        }
    }

    [Test]
    public async Task AnEchoTheFilterHides_StillAgesOut_SoItCannotComeBack()
    {
        // A weak echo painted with the filter off; the helm turns the
        // filter on and the radar sweeps that bearing empty for a few
        // revolutions; the filter goes off again. The old echo must be gone,
        // not shown again from minutes ago.
        var image = Image();
        Paint(image, 16, Cells(16, (15, 1)));
        image.SetClutterFilter(true);
        for (int rev = 0; rev < 3; rev++)
        {
            Paint(image, 60, Cells(16));
            Paint(image, 16, Cells(16));
        }
        image.SetClutterFilter(false);
        await Assert.That(image.Row(16).ToArray()).IsEquivalentTo(new byte[] { 0, 0, 0, 0 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AHiddenByte_IsNeverStored()
    {
        // With the filter on a weak spoke clears an old echo to 0, not to
        // its own hidden byte, which a later filter change would reveal.
        var image = Image(clutterFilter: true);
        Paint(image, 16, Cells(16, (15, 4)));
        Paint(image, 60, Cells(16));
        Paint(image, 16, Cells(16, (15, 1)));
        await Assert.That(image.Row(16)[3]).IsEqualTo((byte)0);
        image.SetClutterFilter(false);
        await Assert.That(Colour(image, 16, 3)).IsEqualTo(0u);
    }

    [Test]
    public async Task SetClutterFilter_ChangesThePaletteNotTheCells()
    {
        var image = Image();
        Paint(image, 16, Cells(16, (15, 1)));
        image.SetClutterFilter(true);
        await Assert.That(image.Row(16)[3]).IsEqualTo((byte)1);
        await Assert.That(Colour(image, 16, 3)).IsEqualTo(0u);
        image.SetClutterFilter(false);
        await Assert.That(Colour(image, 16, 3)).IsEqualTo(Blue);
    }
}
