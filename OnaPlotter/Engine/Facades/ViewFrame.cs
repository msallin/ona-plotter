using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// What the view reads from the page's per-tick frame: the own position
/// (when there is a fix) for follow, and the true up-angles for course-up
/// and head-up.
/// </summary>
/// <param name="HasFix">Whether <see cref="Lat"/> and <see cref="Lon"/> are a
/// position.</param>
public readonly record struct ViewFrame(bool HasFix, double Lat, double Lon, UpAngles Up)
{
    /// <summary>
    /// The view's part of <paramref name="frame"/>. The up-angles are the
    /// frame's <see cref="FramePayload.Rotation"/>, what the chart
    /// turns by (<see cref="ChartRotation"/>): head-up the true
    /// heading, course-up the own COG vector's true angle (null while the
    /// fix is stale), each null when it does not resolve to true, and the
    /// chart then shows north up. They come with or without a fix: head-up
    /// needs a heading, not a position.
    /// </summary>
    public static ViewFrame From(FramePayload frame)
    {
        var up = new UpAngles(frame.Rotation.HeadUpRad, frame.Rotation.CourseUpRad);
        return frame.Pos is { } p ? new ViewFrame(true, p.Lat, p.Lon, up) : new ViewFrame(false, 0, 0, up);
    }
}

/// <summary>
/// The own-ship layer with the view reading the frame on its way: every
/// <see cref="IOwnShipLayer.ApplyFrame"/> gives the view its
/// <see cref="ViewFrame"/> (follow, orientation), then goes to
/// <paramref name="inner"/>, as does every other call. <paramref name="read"/>
/// is where the view's part comes from (<see cref="ViewFrame.From"/> by
/// default), so the source of the up-angles can change in one place.
/// </summary>
public sealed class ViewFrameTap(ViewLayer view, IOwnShipLayer inner, Func<FramePayload, ViewFrame>? read = null)
    : IOwnShipLayer
{
    private readonly Func<FramePayload, ViewFrame> _read = read ?? ViewFrame.From;

    /// <summary>The own-ship layer behind the tap.</summary>
    public IOwnShipLayer Inner => inner;

    public void ApplyFrame(FramePayload frame)
    {
        view.ApplyFrame(_read(frame));
        inner.ApplyFrame(frame);
    }

    public void SetShipLinesVisible(bool enabled) => inner.SetShipLinesVisible(enabled);
    public void SetDistanceRings(bool enabled, double baseNm, int count) => inner.SetDistanceRings(enabled, baseNm, count);
    public void SetCogVectorMinutes(double minutes) => inner.SetCogVectorMinutes(minutes);
    public void ClearCourseLine() => inner.ClearCourseLine();
    public void SetOwnMmsi(string mmsi) => inner.SetOwnMmsi(mmsi);
    public void SetOwnCallsign(string callsign) => inner.SetOwnCallsign(callsign);
}
