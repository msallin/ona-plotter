using System.Globalization;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>How the History map draws a segment.</summary>
public enum SegmentStyle
{
    /// <summary>Solid polyline for a moving trip.</summary>
    Moving,
    /// <summary>Dashed polyline for a stationary dwell, so the helm
    /// can see where the boat swung at anchor.</summary>
    StationaryLine,
    /// <summary>Single dot at the dwell's middle fix; keeps the eye on
    /// the passages instead of the dwell jitter.</summary>
    StationaryDot,
}

/// <summary>
/// Pure-function helpers used by the History page to turn
/// <see cref="TrackPoint"/>+<see cref="TrackSegment"/> pairs into the
/// per-segment payload the History map draws: its points, render
/// style, colour and pre-formatted hover tooltip. Every styling decision
/// lives here; the map only draws the payload.
/// </summary>
public static class HistorySegmentRender
{
    // Colours are var(--token, fallback) theme references that the map
    // resolves in the chart's theme, and again when that changes.

    /// <summary>First trip colour: the live-track token, so a one-trip
    /// view keeps the colour the helm knows from the Map page.</summary>
    public const string MovingBaseColor = "var(--map-own, #ec4899)";
    /// <summary>Neutral token for every stationary dwell.</summary>
    public const string StationaryColor = "var(--map-stationary, #94a3b8)";
    /// <summary>Playback scrub marker.</summary>
    public const string PlaybackColor = "var(--map-playback, #fbbf24)";
    /// <summary>Current boat position marker.</summary>
    public const string BoatColor = "var(--map-accent, #60a5fa)";

    /// <summary>Moving trips cycle through these hues so consecutive
    /// passages are distinguishable without opening the tooltip.</summary>
    public static IReadOnlyList<string> TripPalette { get; } =
    [
        MovingBaseColor,
        "var(--map-trip-2, #a78bfa)", "var(--map-trip-3, #fbbf24)", "var(--map-trip-4, #34d399)",
        "var(--map-trip-5, #60a5fa)", "var(--map-trip-6, #f87171)", "var(--map-trip-7, #22d3ee)",
        "var(--map-trip-8, #fb923c)",
    ];

    /// <summary>One segment as the History map draws it.
    /// <para><c>Index</c> is the segment's position in the segments array,
    /// reported back on a map click so that the trip panel opens for it.</para>
    /// <para><c>Points</c> are the segment's part of the track; a dot has the
    /// middle one alone. The hover's "Depth here" line has the depth of the
    /// nearest, in <c>DepthUnit</c>. <c>Tooltip</c> is
    /// rendered as HTML, so the formatter only emits plain text plus
    /// <c>&lt;br&gt;</c> / <c>&lt;b&gt;</c>.</para></summary>
    public sealed record SegmentPayload(
        int Index,
        ReadOnlyMemory<TrackPoint> Points,
        SegmentStyle Style,
        string Color,
        string Tooltip,
        Unit DepthUnit);

    /// <summary>The <paramref name="segments"/> of the track
    /// <paramref name="points"/>, each with its points, style, colour and
    /// tooltip.
    /// <para>
    /// <paramref name="tooltipTimeZone"/> defaults to the host's local
    /// timezone (the helm reads the helm clock, not UTC); tests pass
    /// <see cref="TimeZoneInfo.Utc"/> for deterministic output.
    /// </para>
    /// </summary>
    public static List<SegmentPayload> BuildSegmentPayload(
        TrackPoint[] points, TrackSegment[] segments, UnitSystem units,
        TimeZoneInfo? tooltipTimeZone = null, bool stationaryAsDot = true)
    {
        var tz = tooltipTimeZone ?? TimeZoneInfo.Local;
        var output = new List<SegmentPayload>(segments.Length);
        int movingCount = 0;
        for (int segIdx = 0; segIdx < segments.Length; segIdx++)
        {
            var s = segments[segIdx];
            ReadOnlyMemory<TrackPoint> drawn = s.PointsIn(points);
            SegmentStyle style;
            string color;
            if (s.IsStationary)
            {
                style = stationaryAsDot ? SegmentStyle.StationaryDot : SegmentStyle.StationaryLine;
                if (stationaryAsDot) drawn = drawn.Slice(drawn.Length / 2, 1);
                color = StationaryColor;
            }
            else
            {
                // Count only moving segments so the first trip always gets
                // the base colour however many dwells precede it.
                style = SegmentStyle.Moving;
                color = TripPalette[movingCount % TripPalette.Count];
                movingCount++;
            }
            output.Add(new SegmentPayload(
                Index: segIdx,
                Points: drawn,
                Style: style,
                Color: color,
                Tooltip: BuildTooltip(s, units, tz),
                DepthUnit: units.Depth));
        }
        return output;
    }

    /// <summary>Format a segment's stats for the hover
    /// tooltip. Stationary segments lead with the dwell duration;
    /// moving segments lead with distance because that's what the
    /// helm wants to see first for a passage segment. SOG / TWS
    /// rows are omitted when the underlying samples were absent -
    /// rendering "0.0 avg / 0.0 max / 0.0 min kn" on a no-SOG track
    /// would mislead. Times rendered in
    /// <paramref name="tooltipTimeZone"/> (defaults to
    /// <see cref="TimeZoneInfo.Local"/>); tests inject
    /// <see cref="TimeZoneInfo.Utc"/> so the assertion doesn't drift
    /// per CI runner zone.</summary>
    public static string BuildTooltip(TrackSegment s, UnitSystem units, TimeZoneInfo? tooltipTimeZone = null)
    {
        var tz = tooltipTimeZone ?? TimeZoneInfo.Local;
        // ConvertTimeFromUtc requires a UTC-kind input; segments
        // promise UTC by construction (TrackPoint.Timestamp is parsed
        // AdjustToUniversal in TrackApi).
        var startLocal = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(s.StartUtc, DateTimeKind.Utc), tz);
        var endLocal = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(s.EndUtc, DateTimeKind.Utc), tz);
        string when = $"{startLocal:yyyy-MM-dd HH:mm} → {Format.EndTime(startLocal, endLocal)}";
        string duration = Format.TimeToGo(s.Duration.TotalSeconds);
        if (s.IsStationary)
        {
            return $"<b>Stationary</b> · {duration}<br>{when}<br>Pts: "
                + s.PointCount.ToString(CultureInfo.InvariantCulture);
        }
        Unit speed = units.Speed, depth = units.Depth, distance = units.Distance;
        string sogLine = s.SogAvgMs is null
            ? string.Empty
            : $"<br>SOG: {speed.Text(s.SogAvgMs)} avg / {speed.Text(s.SogMaxMs)} max / {speed.Text(s.SogMinMs)} min {speed.Symbol}";
        string windLine = s.WindSpeedAvgMs is null
            ? string.Empty
            : $"<br>TWS avg: {speed.Text(s.WindSpeedAvgMs)} {speed.Symbol}";
        // Depth aggregates: helm reads "did this leg ever shoal?"
        // off this single line. Min before max so the leg's
        // shallowest moment (closest to grounding) is the eye-catch
        // - what the helm cares about most when planning a return
        // trip over the same route.
        string depthLine = s.DepthAvgM is null
            ? string.Empty
            : $"<br>Depth: {depth.Text(s.DepthAvgM)} avg / {depth.Text(s.DepthMinM)} min / {depth.Text(s.DepthMaxM)} max {depth.Symbol}";
        return $"<b>Moving</b> · {duration} · {distance.Text(s.DistanceMetres)} {distance.Symbol}<br>{when}{sogLine}{windLine}{depthLine}";
    }
}
