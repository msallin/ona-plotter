using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// Where a followed boat sits on the chart: with more chart ahead of it than
/// astern (<see cref="LookAhead"/>), in the part of the chart the HUD leaves
/// free (<see cref="HudBoxes"/>).
/// <para><b>Moves.</b> A new place is a shift of a second
/// (<see cref="CameraAnimator.ShiftFollowTo"/>), so a tack slides the boat
/// across rather than jumping it; none starts under a finger. On a chart of
/// another size, once the HUD is measured on it, and where follow engages, the
/// boat is put there at once. The place is asked for again with every frame of
/// the page, so what a finger held up is made up for.</para>
/// <para><b>Hold.</b> While the helm is at something the boat stays where it
/// is on the screen, unless it would be hidden there: under the HUD, or off the
/// chart.</para>
/// </summary>
/// <param name="camera">The camera whose anchor it places.</param>
/// <param name="animator">Its shifts.</param>
/// <param name="mayMove">Whether no gesture runs.</param>
/// <param name="requestFrame">Asks for an animation frame.</param>
/// <param name="time">The clock of <see cref="HudSettles"/>.</param>
public sealed class FollowAnchor(MapCamera camera, CameraAnimator animator, Func<bool> mayMove, Action requestFrame,
    TimeProvider time) : IDisposable
{
    /// <summary>How long the HUD is still before the boat makes use of the
    /// little room a card gave back: a readout that changes its width every few
    /// seconds must not move it.</summary>
    public static readonly TimeSpan HudSettles = TimeSpan.FromSeconds(10);

    /// <summary>How close to the boat a HUD box or the chart's edge may come
    /// before it hides it: half the boat's icon, CSS px.</summary>
    public const double BoatReachPx = 20;

    private readonly LookAhead _lookAhead = new();
    private readonly HudBoxes _hud = new();
    private Chart _placedFor;
    private bool _held;
    private ITimer? _settle;

    /// <summary>The share of the free chart the boat is moved astern
    /// (<see cref="LookAhead.Fraction"/>).</summary>
    public void SetLookAhead(double fraction)
    {
        _lookAhead.Fraction = fraction;
        Place();
    }

    /// <summary>Where the HUD lies (<see cref="HudBoxes.Set"/>).</summary>
    public void SetHudBoxes(double[] boxes)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        _hud.Set(boxes);
        _settle ??= time.CreateTimer(static s => ((FollowAnchor)s!).OnHudSettled(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _settle.Change(HudSettles, Timeout.InfiniteTimeSpan);
        Place();
    }

    /// <summary>Takes the course and speed of <paramref name="frame"/>.</summary>
    public void Update(in ViewFrame frame, OrientationMode mode)
    {
        _lookAhead.Update(frame.Up.CourseUpRad, frame.SettledCourseRad, frame.SpeedMps,
            ChartOrientation.Turns(mode, frame.Up),
            mode == OrientationMode.Waypoint ? frame.Up.WaypointUpRad : null);
        Place();
    }

    /// <summary>Whether the helm is at something.</summary>
    public void Hold(bool held)
    {
        if (held == _held) return;
        _held = held;
        if (held) animator.CancelShift();
        else Place();
    }

    /// <summary>Takes the followed boat to its place, unless something keeps
    /// it where it is.</summary>
    public void Place()
    {
        if (!camera.IsFollowing) return;
        if (_placedFor != ChartNow)
        {
            PlaceAtOnce();
            requestFrame();
            return;
        }
        if (!mayMove() || (_held && !IsBoatHidden)) return;
        var to = Offset();
        if ((to - animator.TargetFollowOffset).Length >= ViewLayer.FollowPanMinPx) animator.ShiftFollowTo(to);
    }

    /// <summary>Puts the anchor in its place without a shift, for a follow that
    /// engages.</summary>
    public void PlaceAtOnce()
    {
        animator.CancelShift();
        camera.SetFollowOffset(Offset());
        _placedFor = ChartNow;
    }

    /// <summary>Shifts the anchor to its place from where the camera has it
    /// now, on whatever chart that was.</summary>
    public void PlaceFromHere()
    {
        _placedFor = ChartNow;
        Place();
    }

    public void Dispose() => _settle?.Dispose();

    private void OnHudSettled()
    {
        _hud.Settle();
        Place();
    }

    private bool IsBoatHidden
    {
        get
        {
            var at = camera.ViewportCenter + animator.TargetFollowOffset;
            return at.X < BoatReachPx || at.X > camera.ViewportWidth - BoatReachPx
                || at.Y < BoatReachPx || at.Y > camera.ViewportHeight - BoatReachPx
                || _hud.Covers(at, BoatReachPx);
        }
    }

    private ScreenPoint Offset()
    {
        var chart = ChartNow;
        return _lookAhead.Place(chart.Width, chart.Height, chart.HudMeasured ? _hud.Covered : default);
    }

    private Chart ChartNow => new(camera.ViewportWidth, camera.ViewportHeight,
        _hud.IsFor(camera.ViewportWidth, camera.ViewportHeight));

    // The chart's size, and whether the HUD was measured on it.
    private readonly record struct Chart(double Width, double Height, bool HudMeasured);
}
