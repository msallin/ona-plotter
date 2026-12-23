using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Sends an engine that is back from a GPU context loss the global map
/// state the page last asked for, by replaying a
/// <see cref="MapControlState"/> through the same
/// <see cref="IMapControlsJs"/> / <see cref="IMapAisJs"/> calls that set it.
/// A null member was never set and is skipped, so the engine keeps its own
/// default for it.
/// <para>The Map page's engine reset (<see cref="MapEngineReset"/>) runs
/// the replay after the active MOB pins and the AIS snapshot and before
/// every other push, because those assume this state (night palette, harbor
/// mode, orientation) is in place.</para>
/// <para>Replaying through the recorders writes each member back with the
/// value it already holds, so a second replay issues the same calls.</para>
/// <para>When adding a member to <see cref="MapControlState"/>: replay it
/// here (the reflection test in <c>MapControlStateReplayTests</c> fails for
/// a member that is not).</para>
/// </summary>
public static class MapControlStateReplay
{
    /// <summary>Replays every set member: the server URL, follow, night
    /// mode, orientation, the own-ship lines, the own boat's identity, then
    /// harbor mode.</summary>
    public static async Task ReplayAsync(MapControlState state, IMapControlsJs controls, IMapAisJs ais)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(ais);

        if (state.SignalKBaseUrl is { } url) await controls.SetSignalKBaseUrlAsync(url);
        if (state.Follow is { } follow) await controls.SetFollowAsync(follow);
        if (state.NightMode is { } night) await controls.SetNightModeAsync(night);
        if (state.Orientation is { } orientation) await controls.SetMapOrientationAsync(orientation);
        if (state.ShipLinesVisible is { } shipLines) await controls.SetShipLinesVisibleAsync(shipLines);
        if (state.OwnMmsi is { } mmsi) await ais.SetOwnMmsiAsync(mmsi);
        if (state.OwnCallsign is { } callsign) await ais.SetOwnCallsignAsync(callsign);
        if (state.HarborMode is { } harbor) await ais.SetHarborModeAsync(harbor);
    }
}
