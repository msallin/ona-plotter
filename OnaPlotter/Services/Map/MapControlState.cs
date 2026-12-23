namespace OnaPlotter.Services.Map;

/// <summary>
/// The global map state the Map page sets through <c>IMapControlsJs</c>
/// and <c>IMapAisJs</c> (flags, rings, radar trims, own-ship identity),
/// as last requested, for one map. An engine that loses its state (GPU
/// context loss, re-initialisation) is brought back by replaying it. A
/// null member was never set, so a replay skips it and the engine keeps
/// its own default. Engine-neutral: the same state serves every engine.
/// <para>The wrappers assign the member they set on every call, before the
/// JS call, so the state holds even when that call is lost. Plain
/// assignment: a set allocates nothing. One instance per
/// <c>MapSurfaces</c>, so a new engine session starts empty.</para>
/// <para>Only the recording wrappers hold this writable class; every
/// other holder (<c>MapSurfaces.ControlState</c>, a replay) gets the
/// <see cref="IMapControlStateView"/>, so the state can only say what the
/// page asked the engine for.</para>
/// <para>When adding a member: add it to <see cref="IMapControlStateView"/>
/// too, assign it in the wrapper method that sets it
/// (<c>MapControlsJs</c> / <c>MapAisJs</c>), replay it in
/// <see cref="MapControlStateReplay"/> and pin it in
/// <c>MapControlStateTests</c>.</para>
/// </summary>
public sealed class MapControlState : IMapControlStateView
{
    public bool? NightMode { get; set; }
    public bool? BigType { get; set; }
    /// <summary><c>"north"</c> / <c>"course"</c> / <c>"head"</c>.</summary>
    public string? Orientation { get; set; }
    public bool? Follow { get; set; }
    public DistanceRingsState? DistanceRings { get; set; }
    public bool? ShipLinesVisible { get; set; }
    public CogVectorState? CogVectorMinutes { get; set; }
    public RadarRangeRingsState? RadarRangeRings { get; set; }
    public bool? RadarUseWireBearing { get; set; }
    public bool? RadarClutterFilter { get; set; }
    public double? RadarBearingCorrectionDeg { get; set; }
    public string? SignalKBaseUrl { get; set; }
    public string? OwnMmsi { get; set; }
    public string? OwnCallsign { get; set; }
    public bool? AisLabelsVisible { get; set; }
    public bool? HarborMode { get; set; }
}

/// <summary>Read-only view of a <see cref="MapControlState"/>: what a
/// replay reads. Null members were never set.</summary>
public interface IMapControlStateView
{
    bool? NightMode { get; }
    /// <summary>The big-type label size (<c>IMapControlsJs.SetBigTypeAsync</c>).</summary>
    bool? BigType { get; }
    /// <summary><c>"north"</c> / <c>"course"</c> / <c>"head"</c>.</summary>
    string? Orientation { get; }
    bool? Follow { get; }
    DistanceRingsState? DistanceRings { get; }
    bool? ShipLinesVisible { get; }
    CogVectorState? CogVectorMinutes { get; }
    RadarRangeRingsState? RadarRangeRings { get; }
    bool? RadarUseWireBearing { get; }
    bool? RadarClutterFilter { get; }
    double? RadarBearingCorrectionDeg { get; }
    string? SignalKBaseUrl { get; }
    string? OwnMmsi { get; }
    string? OwnCallsign { get; }
    bool? AisLabelsVisible { get; }
    bool? HarborMode { get; }
}

public readonly record struct DistanceRingsState(bool Enabled, double BaseNm, int Count);

public readonly record struct CogVectorState(double OwnMinutes, double AisMinutes);

public readonly record struct RadarRangeRingsState(bool Enabled, int Count);
