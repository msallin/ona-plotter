using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// The server track split into drawable segments, each in the bucket of the
/// fix it ends at. Where a fix lies outside the clip the line is broken, so no
/// chord is drawn across the stretch outside.
///
/// <para>Example, as (lat, lon, bucket) with a clip up to latitude 2.5:
/// (0,0,1) (1,1,1) (2,2,2) (3,3,2) (4,4,2) (2,5,2) (1,6,2) gives the segments
/// (0,0)-(1,1) in bucket 1, and (1,1)-(2,2) and (2,5)-(1,6) in bucket 2.</para>
///
/// <para><b>Clip.</b> The clip is the view padded by half its size each way
/// (<see cref="ClipFor"/>), and the split is redone only once the view leaves
/// that box (<see cref="Covers"/>), so pans and zoom-ins inside it, follow
/// mode included, cost nothing.</para>
///
/// <para><b>Placement.</b> Each kept point is placed in the
/// world copy nearest the previous one, and the clip compares longitudes
/// the short way round, so a track or a view across the antimeridian is
/// neither drawn across the world nor clipped away.</para>
/// </summary>
public static class TrackSplit
{
    /// <summary>The clip for a view: the view padded by half its height
    /// and half its width each way.</summary>
    public static GeoBounds ClipFor(GeoBounds view)
    {
        double padLat = Math.Abs(view.North - view.South) * 0.5;
        double padLon = Math.Abs(view.East - view.West) * 0.5;
        return new GeoBounds(view.South - padLat, view.West - padLon, view.North + padLat, view.East + padLon);
    }

    /// <summary>Whether <paramref name="view"/> still lies inside the
    /// <paramref name="clip"/> the track was last split for; once it does
    /// not, the layer splits again for <see cref="ClipFor"/> the view.</summary>
    public static bool Covers(GeoBounds clip, GeoBounds view)
    {
        double shift = ShiftNear(0.5 * (view.West + view.East), 0.5 * (clip.West + clip.East));
        return view.South >= clip.South && view.North <= clip.North
            && view.West + shift >= clip.West && view.East + shift <= clip.East;
    }

    /// <summary>
    /// Writes the segments of <paramref name="fixes"/>, oldest first, into
    /// <paramref name="destination"/>; returns how many.
    /// </summary>
    /// <param name="clip">Only the fixes inside it count, its edges included;
    /// null for all.</param>
    /// <param name="destination">At least <c>fixes.Length - 1</c> long.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/>
    /// is too short.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A fix that counts is not
    /// finite.</exception>
    public static int Split(ReadOnlySpan<TrackFix> fixes, GeoBounds? clip, Span<TrackStroke> destination)
    {
        if (destination.Length < fixes.Length - 1)
            throw new ArgumentException($"needs room for {fixes.Length - 1} segments", nameof(destination));
        int count = 0;
        // The last kept point, or null after an excluded one; placement
        // continues from `anchor` across gaps so the whole track stays in
        // one world copy.
        WorldPoint? previous = null;
        WorldPoint? anchor = null;
        foreach (var fix in fixes)
        {
            if (clip is { } box && !Contains(box, fix.Lat, fix.Lon))
            {
                previous = null;
                continue;
            }
            var p = Projection.ToWorld(fix.Lat, fix.Lon);
            if (anchor is { } a) p = WorldWrap.Continue(p, a.X);
            if (fix.HasLine && previous is { } start) destination[count++] = new TrackStroke(start, p, fix.Bucket);
            previous = anchor = p;
        }
        return count;
    }

    private static bool Contains(GeoBounds clip, double lat, double lon)
    {
        double near = lon + ShiftNear(lon, 0.5 * (clip.West + clip.East));
        return lat >= clip.South && lat <= clip.North && near >= clip.West && near <= clip.East;
    }

    // Whole turns (degrees) that move `lon` within half a turn of
    // `reference`: the world-copy rule in degrees (one world is 360).
    private static double ShiftNear(double lon, double reference) =>
        -360.0 * VectorGeometry.WorldsAway(lon / 360.0, reference / 360.0);
}
