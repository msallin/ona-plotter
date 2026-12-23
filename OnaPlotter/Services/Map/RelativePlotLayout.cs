namespace OnaPlotter.Services.Map;

/// <summary>
/// The flat numeric record <see cref="RelativePlotModel"/> packs for
/// <c>relativePlot.js</c>: one array of finite doubles (no NaN, which JSON
/// can't carry), a header, then <see cref="TargetStride"/> values per AIS
/// target, <see cref="BeaconStride"/> per distress beacon and
/// <see cref="MobStride"/> per MOB. Positions are metres from own boat in
/// screen axes, already turned to the plot's orientation (x right, y up),
/// so the renderer only scales them.
/// <code>
/// [flags, range, ringStep, ringCount, up, ownRot,
///  legFlags, legX, legY, legArrival,
///  anchorFlags, anchorX, anchorY, anchorRadius,
///  targetCount, mobCount, beaconCount,
///  x, y, rot, code, opacity,  ...  (targetCount times, highest priority first)
///  x, y, flags,               ...  (beaconCount times)
///  x, y, flags,               ...  (mobCount times)]
/// </code>
/// <para>When changing the layout: change it here and in the
/// <c>LAYOUT</c> / <c>FLAG</c> / <c>CODE</c> tables of
/// <c>relativePlot.js</c>; <c>RelativePlotLayoutParityTests</c> fails
/// until both agree.</para>
/// </summary>
public static class RelativePlotLayout
{
    // Header slots.
    public const int Flags = 0;
    public const int RangeM = 1;
    public const int RingStepM = 2;
    public const int RingCount = 3;
    /// <summary>The true bearing pointing up the plot, radians; north is
    /// drawn at screen angle <c>-up</c>.</summary>
    public const int UpRad = 4;
    /// <summary>Own-boat icon rotation on screen, radians clockwise from
    /// up; meaningful only with <see cref="FlagOwnRotation"/>.</summary>
    public const int OwnRotRad = 5;
    public const int LegFlags = 6;
    public const int LegX = 7;
    public const int LegY = 8;
    public const int LegArrivalM = 9;
    public const int AnchorFlags = 10;
    public const int AnchorX = 11;
    public const int AnchorY = 12;
    public const int AnchorRadiusM = 13;
    public const int TargetCount = 14;
    public const int MobCount = 15;
    public const int BeaconCount = 16;
    public const int HeaderLength = 17;

    /// <summary>Per target: x, y, rotation (screen radians), code,
    /// opacity (the chart marker's staleness fade, 1 when fresh).</summary>
    public const int TargetStride = 5;
    /// <summary>Per distress beacon: x, y, flags.</summary>
    public const int BeaconStride = 3;
    /// <summary>Per MOB: x, y, flags.</summary>
    public const int MobStride = 3;

    // Bits of the Flags slot.
    public const int FlagOwnPosition = 1;
    public const int FlagFixLost = 2;
    public const int FlagOwnRotation = 4;

    // Bits of the LegFlags slot.
    public const int LegPresent = 1;
    /// <summary>The waypoint lies beyond the plot: the line ends on the
    /// rim and no waypoint or arrival ring is drawn.</summary>
    public const int LegClipped = 2;

    // Bits of the AnchorFlags slot.
    public const int AnchorPresent = 1;
    public const int AnchorIncomplete = 2;
    public const int AnchorRaising = 4;

    // Target code: tone in bits 0-1, band in bits 2-3, then flags.
    public const int CodeToneMask = 3;
    public const int CodeToneShip = 0;
    public const int CodeToneBuddy = 1;
    public const int CodeToneDanger = 2;
    public const int CodeToneRadar = 3;
    public const int CodeBandShift = 2;
    public const int CodeBandMask = 3 << CodeBandShift;
    public const int CodeBandNone = 0;
    public const int CodeBandWarn = 1;
    public const int CodeBandAlarm = 2;
    /// <summary>Beyond the plot, drawn on the rim at its bearing.</summary>
    public const int CodePinned = 32;
    public const int CodeHasRotation = 64;

    // Bits of a beacon's or a MOB's flags.
    /// <summary>Beyond the plot, drawn hollow on the rim at its bearing.</summary>
    public const int MarkPinned = 1;
}
