using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Brings an engine that lost its state (GPU context loss, a
/// re-initialisation) back to the global map state the page last asked
/// for, by replaying an <see cref="IMapControlStateView"/> through the
/// same <see cref="IMapControlsJs"/> / <see cref="IMapAisJs"/> calls that
/// set it. A null member was never set and is skipped, so the engine
/// keeps its own default for it.
/// <para>The Map page's engine reset (<see cref="MapEngineReset"/>) runs
/// the replay right after the active MOB pins and before any other
/// controller's <c>ResetAsync</c>, because those pushes assume these flags
/// (night palette, harbor mode, label visibility, orientation) are already
/// in place. Distress goes first regardless.</para>
/// <para><b>What the reset relies on.</b> Either the engine's layers start
/// empty (every layer module re-initialised with the map, its id maps
/// cleared, as a re-created engine session does), or they keep their own
/// state through the loss and redraw it themselves, as Engine A's do on a
/// context restore (contract §9), where the re-push lands on the same
/// records and changes nothing. A layer that kept its id maps while losing
/// its drawing would draw nothing new: the renderers skip adding a marker
/// id they already hold and apply a full AIS snapshot over the records they
/// keep. Only the active MOB pin is re-sent remove-then-add regardless
/// (<see cref="MapResourceController.ResetActiveMobsAsync"/>).</para>
/// <para>Replaying through the recording wrappers writes each member
/// back with the value it already holds, so the state is unchanged and a
/// second replay issues the same calls.</para>
/// <para>When adding a member to <see cref="IMapControlStateView"/>:
/// replay it here (the reflection test in
/// <c>MapControlStateReplayTests</c> fails for a member that is not).</para>
/// </summary>
public static class MapControlStateReplay
{
    /// <summary>Replays every set member in the order the Map page sets
    /// them when the map comes up: the server URL (own-ship popups and flag
    /// URLs resolve against it), follow, night mode, big type, orientation, the COG
    /// vectors, the own-ship lines, the rings and radar trims, the AIS
    /// labels and own identity; harbor mode, which the page sets only on a
    /// toggle, comes last.</summary>
    public static async Task ReplayAsync(IMapControlStateView state, IMapControlsJs controls, IMapAisJs ais)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(ais);

        if (state.SignalKBaseUrl is { } url) await controls.SetSignalKBaseUrlAsync(url);
        if (state.Follow is { } follow) await controls.SetFollowAsync(follow);
        if (state.NightMode is { } night) await controls.SetNightModeAsync(night);
        if (state.BigType is { } bigType) await controls.SetBigTypeAsync(bigType);
        if (state.Orientation is { } orientation) await controls.SetMapOrientationAsync(orientation);
        if (state.CogVectorMinutes is { } cog)
            await controls.SetCogVectorMinutesAsync(cog.OwnMinutes, cog.AisMinutes);
        if (state.ShipLinesVisible is { } shipLines) await controls.SetShipLinesVisibleAsync(shipLines);
        if (state.RadarRangeRings is { } radarRings)
            await controls.SetRadarRangeRingsAsync(radarRings.Enabled, radarRings.Count);
        if (state.DistanceRings is { } rings)
            await controls.SetDistanceRingsAsync(rings.Enabled, rings.BaseNm, rings.Count);
        if (state.RadarUseWireBearing is { } wireBearing) await controls.SetRadarUseWireBearingAsync(wireBearing);
        if (state.RadarClutterFilter is { } clutter) await controls.SetRadarClutterFilterAsync(clutter);
        if (state.RadarBearingCorrectionDeg is { } correction) await controls.SetRadarBearingCorrectionAsync(correction);
        if (state.AisLabelsVisible is { } labels) await ais.SetAisLabelsVisibleAsync(labels);
        if (state.OwnMmsi is { } mmsi) await ais.SetOwnMmsiAsync(mmsi);
        if (state.OwnCallsign is { } callsign) await ais.SetOwnCallsignAsync(callsign);
        if (state.HarborMode is { } harbor) await ais.SetHarborModeAsync(harbor);
    }
}
