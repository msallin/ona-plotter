namespace OnaPlotter.Utilities;

/// <summary>
/// Polyline simplification via the Ramer-Douglas-Peucker algorithm.
/// Reduces a dense GPS track to a smaller set of waypoints that
/// preserve the route shape within a configurable perpendicular-
/// distance tolerance.
///
/// <para>Use case: a recorded trip with a sample every few seconds
/// becomes a route with hundreds of waypoints, which is wasteful
/// when re-sent to chartplotters or replayed. Running the points
/// through RDP at a sailing-realistic tolerance collapses straight
/// runs to two waypoints while preserving headland turns and channel
/// kinks.</para>
///
/// <para>Coordinates are projected to local metres via an equi-
/// rectangular projection anchored at the first point. At the
/// typical sailing scale (under a few hundred nm) the reported
/// perpendicular distance is within ~0.5 % of the true great-circle
/// value; for a 10 m tolerance the projection error is well below
/// 0.1 m, imperceptible against GPS noise.</para>
/// </summary>
public static class RouteSimplify
{
    /// <summary>Tolerance used wherever a recorded GPS track becomes a
    /// route (History "Save as route", GPX <c>trk</c> import). 10 m keeps
    /// headland turns and channel kinks while collapsing GPS-noise
    /// wiggle on straight runs.</summary>
    public const double TrackToRouteToleranceMeters = 10.0;

    /// <summary>Drop intermediate points whose perpendicular distance
    /// to the line between the surviving neighbouring points falls
    /// below <paramref name="toleranceMeters"/>. Endpoints are always
    /// preserved. Inputs of fewer than three points are returned
    /// unchanged. The input list is not mutated.</summary>
    /// <param name="latLon">[lat, lon] pairs in chronological order.</param>
    /// <param name="toleranceMeters">Perpendicular-distance tolerance
    /// in metres. Must be finite and non-negative.</param>
    public static List<double[]> Rdp(IReadOnlyList<double[]> latLon, double toleranceMeters)
    {
        if (!double.IsFinite(toleranceMeters) || toleranceMeters < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(toleranceMeters),
                toleranceMeters,
                "Tolerance must be a finite non-negative number of metres.");
        }

        int n = latLon.Count;
        if (n < 3) return [.. latLon];

        // Project lat/lon to a local Cartesian frame in metres so RDP's
        // perpendicular-distance check reduces to a planar cross-product.
        // Anchor at the first point's latitude; cos(lat) shrinks the lon
        // scale to match the meridional one at that parallel.
        double lat0 = latLon[0][0];
        double lon0 = latLon[0][1];
        double cosLat = Math.Cos(lat0 * GeoMath.DegToRad);
        double mPerDeg = GeoMath.EarthRadiusMeters * GeoMath.DegToRad;

        // Longitudes are unwrapped point-to-point (each step taken the
        // short way round) so a track crossing the antimeridian stays
        // continuous instead of jumping ~360 degrees in the projection.
        var xs = new double[n];
        var ys = new double[n];
        double lon = lon0;
        for (int i = 0; i < n; i++)
        {
            if (i > 0)
            {
                double step = latLon[i][1] - latLon[i - 1][1];
                step -= 360.0 * Math.Round(step / 360.0);
                lon += step;
            }
            xs[i] = (lon - lon0) * cosLat * mPerDeg;
            ys[i] = (latLon[i][0] - lat0) * mPerDeg;
        }

        var keep = new bool[n];
        keep[0] = true;
        keep[n - 1] = true;
        SimplifySegment(xs, ys, keep, 0, n - 1, toleranceMeters * toleranceMeters);

        var result = new List<double[]>();
        for (int i = 0; i < n; i++)
        {
            if (keep[i]) result.Add(latLon[i]);
        }
        return result;
    }

    /// <summary>RDP: find the intermediate point with the greatest
    /// perpendicular distance to the start-end chord; if it exceeds
    /// the tolerance, mark it kept and process both halves. Otherwise
    /// every intermediate point gets dropped. Uses an explicit work
    /// stack rather than recursion: input can come from an uploaded
    /// GPX file, and a pathological track (farthest point always next
    /// to an endpoint) would recurse O(n) deep and overflow the call
    /// stack, which can't be caught. Operates on projected coordinate
    /// arrays so the per-point cost is one cross-product plus one
    /// squared-length comparison.</summary>
    private static void SimplifySegment(
        double[] xs, double[] ys, bool[] keep, int first, int last, double tolSq)
    {
        var work = new Stack<(int Start, int End)>();
        work.Push((first, last));
        while (work.Count > 0)
        {
            var (start, end) = work.Pop();
            int maxIdx = FarthestBeyondTolerance(xs, ys, start, end, tolSq);
            if (maxIdx < 0) continue;
            keep[maxIdx] = true;
            work.Push((start, maxIdx));
            work.Push((maxIdx, end));
        }
    }

    /// <summary>Index of the intermediate point farthest from the
    /// start-end chord, or -1 if there is none or it lies within
    /// tolerance.</summary>
    private static int FarthestBeyondTolerance(
        double[] xs, double[] ys, int start, int end, double tolSq)
    {
        if (end - start < 2) return -1;

        double sx = xs[start], sy = ys[start];
        double ex = xs[end], ey = ys[end];
        double dx = ex - sx, dy = ey - sy;
        double chordLenSq = dx * dx + dy * dy;

        double maxSq = -1;
        int maxIdx = -1;
        for (int i = start + 1; i < end; i++)
        {
            double px = xs[i], py = ys[i];
            double distSq;
            if (chordLenSq == 0)
            {
                // Degenerate chord (start == end): fall back to plain
                // Euclidean distance from the point to the shared end.
                double ddx = px - sx, ddy = py - sy;
                distSq = ddx * ddx + ddy * ddy;
            }
            else
            {
                // Distance to the finite chord segment, not the
                // infinite line through it: a turnaround beyond either
                // end (out-and-back into a bay) lies on that line and
                // would otherwise read as distance 0 and be dropped.
                // Project p onto the chord, clamp to [0, 1], measure
                // to that point. Squared values avoid a sqrt per point.
                double t = (dx * (px - sx) + dy * (py - sy)) / chordLenSq;
                t = Math.Clamp(t, 0.0, 1.0);
                double qx = px - (sx + t * dx), qy = py - (sy + t * dy);
                distSq = qx * qx + qy * qy;
            }
            if (distSq > maxSq)
            {
                maxSq = distSq;
                maxIdx = i;
            }
        }

        return maxIdx < 0 || maxSq <= tolSq ? -1 : maxIdx;
    }
}
