namespace OnaPlotter.Services.Map;

/// <summary>
/// The global map state the Map page sets through <c>IMapControlsJs</c>
/// and <c>IMapAisJs</c> and that no setting holds, as last requested, for
/// one map. An engine back from a GPU context loss gets it again
/// (<see cref="MapControlStateReplay"/>). A null member was never set, so a
/// replay skips it and the engine keeps its own default. Engine-neutral:
/// the same state serves every engine. The display values that come from
/// Settings are <see cref="MapDisplaySettingsController"/>'s.
/// <para>The recorders (<c>StateRecordingControls</c>,
/// <c>StateRecordingAis</c>) assign the member on every call, before the
/// engine's own call, so the state holds even when that call is lost. One
/// instance per <c>MapSurfaces</c>, so a new engine session starts
/// empty.</para>
/// <para>When adding a member: assign it in the recorder method that sets
/// it, replay it in <see cref="MapControlStateReplay"/> and pin it in
/// <c>MapControlStateTests</c>.</para>
/// </summary>
public sealed class MapControlState
{
    public bool? NightMode { get; set; }
    /// <summary><c>"north"</c> / <c>"course"</c> / <c>"head"</c>.</summary>
    public string? Orientation { get; set; }
    public bool? Follow { get; set; }
    public bool? ShipLinesVisible { get; set; }
    public string? SignalKBaseUrl { get; set; }
    public string? OwnMmsi { get; set; }
    public string? OwnCallsign { get; set; }
    public bool? HarborMode { get; set; }
}
