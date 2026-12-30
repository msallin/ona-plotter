namespace OnaPlotter.Engine.Render;

/// <summary>
/// A layer's batch origin near the camera, so the float32 offsets its
/// records hold from it stay exact on screen at any zoom: a point the
/// renderer draws errs by its offset times float32's rounding, which at
/// zoom 24 is pixels for a point a few nautical miles from its origin.
/// <see cref="Update"/> keeps the origin while every point on screen, written
/// as an offset from it, errs by at most <see cref="MaxOffsetErrorPx"/> and
/// the camera centre is at most half a world away, and otherwise moves it to
/// the camera centre; a layer rewrites its batches when it moved. What a
/// layer places next to the origin is so in the world copy around the camera.
/// A pan of a few screens costs nothing; a zoom-in far from the origin moves it
/// once. Allocation free.
/// </summary>
public sealed class CameraOrigin
{
    /// <summary>The largest error, in screen px, of a point written as a
    /// float offset from the origin before the origin moves.</summary>
    public const double MaxOffsetErrorPx = 0.25;

    // A float32's relative rounding error (half its 24-bit precision).
    private const double FloatRounding = 1.0 / (1 << 24);

    private bool _set;

    /// <summary>The origin; the camera centre of the last move.</summary>
    public WorldPoint Value { get; private set; }

    /// <summary>Moves the origin to the camera centre when a point on screen
    /// would err by more than <see cref="MaxOffsetErrorPx"/>, or it is over
    /// half a world away (or was never set); true when it moved.</summary>
    public bool Update(MapCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        var centre = camera.Center;
        var origin = Value;
        double dx = Math.Abs(centre.X - origin.X);
        double reach = Math.Max(dx, Math.Abs(centre.Y - origin.Y))
            + Math.Max(camera.ViewportWidth, camera.ViewportHeight) / camera.Scale;
        if (_set && dx <= 0.5 && reach * camera.Scale * FloatRounding <= MaxOffsetErrorPx) return false;
        Value = centre;
        _set = true;
        return true;
    }
}
