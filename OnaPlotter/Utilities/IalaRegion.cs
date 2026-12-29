namespace OnaPlotter.Utilities;

/// <summary>
/// The buoyage region of a place. In IALA Region A the port hand marks are red
/// and the starboard hand ones green, in Region B the other way round.
/// <para>
/// Region B is drawn by coarse boxes, after the map of regions in IALA
/// Recommendation R1001: along its lines round the Americas, and round the
/// coasts of Japan, the Republic of Korea, Taiwan and the Philippines, for
/// which it has none. A mark close to a border may be given the other region:
/// most often Region A, as the boxes stay clear of the neighbours.
/// </para>
/// </summary>
public static class IalaRegion
{
    private readonly record struct Box(double South, double North, double West, double East)
    {
        public bool Contains(double lat, double lon) => lat >= South && lat <= North && lon >= West && lon <= East;
    }

    private static readonly Box[] RegionB =
    [
        // The Americas with Hawaii and Bermuda. The limits are 10 N in the
        // Pacific, 120 W south of it, 35 W in the Atlantic and 20 W south of 5 N.
        new(10, 55, -180, -35),
        new(5, 10, -120, -35),
        new(-90, 5, -120, -20),
        // Alaska without Chukotka, Canada without Greenland.
        new(55, 61, -180, -54),
        new(61, 64, -173, -60),
        new(64, 70, -169, -60),
        new(70, 73, -169, -67),
        new(73, 84, -169, -76),
        // The Aleutians beyond the antimeridian.
        new(51, 54, 172, 180),
        // The Philippines, without Sabah.
        new(7.7, 21.7, 116.9, 127),
        new(4.5, 7.7, 119.35, 126.5),
        // Taiwan and the Ryukyus, clear of the Chinese coast.
        new(21.7, 24.9, 119.2, 154),
        new(24.9, 25.7, 120.5, 154),
        new(25.7, 30, 122.9, 154),
        // Japan and the Republic of Korea, without the north of Korea, Russia
        // and the Kurils.
        new(30, 32, 128, 146),
        new(32, 38, 124, 146),
        new(38, 38.6, 128, 132),
        new(38, 43.6, 138, 146),
        new(43.6, 45.6, 138, 145.3),
    ];

    /// <summary>Whether the place is in Region B. Everything outside the boxes
    /// is Region A.</summary>
    public static bool IsB(double lat, double lon)
    {
        foreach (ref readonly var box in RegionB.AsSpan())
            if (box.Contains(lat, lon)) return true;
        return false;
    }
}
