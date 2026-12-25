using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Radar;

/// <summary>
/// Turns one radar's spoke frames into its <see cref="RadarPolarImage"/>:
/// decode, refuse what cannot be painted, follow the wire range, paint. The
/// map placement is not here (where the picture sits is the renderer's job;
/// it reads <see cref="Range"/> and <see cref="GeometryVersion"/> here).
/// <list type="bullet">
/// <item>A spoke without data is refused, and so is one with a field past
/// 32 bits (<see cref="RadarSpoke.ValueOutOfRange"/>); the other spokes of
/// its frame still paint. So is one whose angle (or, when it is the one
/// painted, its bearing) lies outside <c>0..spokesPerRevolution-1</c>,
/// rather than wrapped onto a wrong bearing; the first such spoke is
/// logged once per processor. These are the only checks on a spoke:
/// <see cref="RadarPolarImage.PaintSpoke"/> relies on them.</item>
/// <item>Geometry is per spoke: the picture's rim stands for
/// <see cref="Range"/> metres, the wire range once a spoke carried one,
/// else the control range. A new wire range clears the picture (it was
/// drawn at the old scale), and only spokes at the new range count for
/// the frame's outcome. A change of spoke length alone keeps
/// the picture: the reduction is per spoke.</item>
/// <item>Heading is read once per frame (<see cref="HeadingRad"/>).</item>
/// </list>
/// Allocation-free per frame once the decoder has seen the largest frame.
/// </summary>
public sealed class RadarFrameProcessor : IRadarFrameHandler
{
    private readonly RadarSpokeDecoder _decoder = new();
    private readonly ILogger _logger;
    private readonly string _radarId;
    private LogGate _badAngleLog = LogGate.Once();

    /// <param name="radarId">Named in the log.</param>
    /// <param name="image">The picture to paint.</param>
    /// <param name="controlRange">The radar's range control in metres;
    /// 0 or less reads as <see cref="RadarOverlayLimits.DefaultRangeMetres"/>
    /// until a spoke carries a range.</param>
    public RadarFrameProcessor(string radarId, RadarPolarImage image, int controlRange, ILogger logger)
    {
        _radarId = radarId;
        Image = image;
        _logger = logger;
        Range = (uint)(controlRange > 0 ? controlRange : RadarOverlayLimits.DefaultRangeMetres);
        int ignored = image.Palette.LegendEntriesIgnored;
        if (ignored > 0)
        {
            // A byte has 256 values; a longer legend is a provider bug.
            _logger.LogWarning("Radar {RadarId}: legend has {Count} entries; the {Ignored} past 256 are ignored",
                radarId, RadarPalette.Size + ignored, ignored);
        }
    }

    public RadarPolarImage Image { get; }

    /// <summary>Own true heading in radians from true north; null when
    /// unknown (never magnetic, never COG: see
    /// <see cref="RadarSpokeMath.ComputeSpokeIndex"/>).</summary>
    public double? HeadingRad { get; set; }

    /// <summary>Told the boat's true heading, in radians, that a frame's
    /// spokes carry (their bearing less their angle) while
    /// <see cref="HeadingRad"/> is unknown: once per frame, before its first
    /// spoke with a bearing is painted.</summary>
    public Action<double>? WireHeadingRead { get; set; }

    /// <summary>The helm trusts the wire bearing over own heading.</summary>
    public bool UseWireBearing { get; set; }

    /// <summary>The helm bearing trim in spokes
    /// (<see cref="RadarSpokeMath.BearingTrimSpokes"/>).</summary>
    public int AlignmentSpokes { get; set; }

    /// <summary>Metres the picture's rim stands for: the wire range once a
    /// spoke carried one, else the control range.</summary>
    public uint Range { get; private set; }

    /// <summary>Range of the last spoke that carried one; 0 before.</summary>
    public uint WireRange { get; private set; }

    /// <summary>Bumped whenever <see cref="Range"/> changes, so the
    /// renderer re-places the picture and its rings.</summary>
    public int GeometryVersion { get; private set; }

    /// <summary>The control range C# knows (metres). It sizes the picture
    /// only until the first spoke reports a wire range; from then on the
    /// wire range is authoritative, so a control value that disagrees or
    /// arrives late never rescales the picture.</summary>
    public void SetControlRange(int range)
    {
        if (range <= 0 || WireRange > 0 || (uint)range == Range) return;
        Image.Reset();
        Range = (uint)range;
        GeometryVersion++;
    }

    public RadarFrameOutcome HandleFrame(ReadOnlySpan<byte> frame, ref RadarSocketStats stats)
    {
        var error = _decoder.Decode(frame);
        if (error != RadarDecodeError.None)
        {
            stats.NoteBadFrame(error);
            return RadarFrameOutcome.BadFrame;
        }
        ReadOnlySpan<RadarSpoke> spokes = _decoder.Spokes;
        if (spokes.IsEmpty)
        {
            stats.NoteReject(RadarRejectReason.EmptyFrame);
            return RadarFrameOutcome.Refused;
        }

        // Heading is read, and turned into its spoke offset, once per frame.
        int? headingOffset = RadarSpokeMath.HeadingOffset(HeadingRad, Image.Spokes);
        bool tellWireHeading = headingOffset is null && WireHeadingRead is not null;
        bool accepted = false;
        bool painted = false;
        foreach (ref readonly RadarSpoke spoke in spokes)
        {
            if (spoke.ValueOutOfRange)
            {
                stats.NoteRefused(RadarRejectReason.ValueOutOfRange);
                continue;
            }
            if (spoke.DataLength == 0)
            {
                stats.NoteRefused(RadarRejectReason.EmptyData);
                continue;
            }
            if (!Accept(spoke, headingOffset is not null, ref stats)) continue;
            stats.NoteAccepted();
            accepted = true;
            if (spoke.Range > 0 && spoke.Range != WireRange)
            {
                ApplyWireRange(spoke.Range);
                // What this frame painted so far is gone; only spokes at
                // the new range count for its outcome.
                painted = false;
            }
            if (tellWireHeading && spoke.Bearing is uint bearing)
            {
                WireHeadingRead!(((long)bearing - spoke.Angle) * 2 * Math.PI / Image.Spokes);
                tellWireHeading = false;
            }
            if (!Image.PaintSpoke(spoke.Angle, spoke.Bearing, spoke.Data(frame), headingOffset, UseWireBearing, AlignmentSpokes))
            {
                stats.NoteReject(RadarRejectReason.NoHeading);
                continue;
            }
            painted = true;
        }
        if (!accepted) return RadarFrameOutcome.Refused;
        return painted ? RadarFrameOutcome.Painted : RadarFrameOutcome.Unplaced;
    }

    // Refuses a spoke whose angle, or painted bearing, is outside the
    // revolution (see the class remarks). The one place that checks it:
    // RadarPolarImage.PaintSpoke relies on it.
    private bool Accept(in RadarSpoke spoke, bool headingKnown, ref RadarSocketStats stats)
    {
        int n = Image.Spokes;
        stats.NoteAngle(spoke.Angle);
        bool usesBearing = RadarSpokeMath.PaintsWireBearing(spoke.Bearing, UseWireBearing, headingKnown);
        if (RadarSpokeMath.SpokeInRange(spoke.Angle, spoke.Bearing, n, usesBearing)) return true;
        long value = usesBearing ? spoke.Bearing!.Value : spoke.Angle;
        stats.NoteRefused(RadarRejectReason.Angle, value);
        if (_badAngleLog.ShouldLog())
        {
            _logger.LogWarning("Radar {RadarId}: dropping spokes outside 0..{MaxIndex}: {Value} (spokesPerRevolution {Spokes}, max angle seen {MaxAngle})",
                _radarId, n - 1, value, n, stats.MaxAngleSeen);
        }
        return false;
    }

    // A spoke reported a new wire range: the picture is at the old scale,
    // so it goes, and the rim follows the wire range from now on.
    private void ApplyWireRange(uint range)
    {
        bool changed = range != Range;
        WireRange = range;
        Range = range;
        Image.Reset();
        if (changed) GeometryVersion++;
    }
}
