using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IMapAisJs"/> on the engine: AIS calls go to the AIS layer, AtoN
/// calls to the AtoN layer and the own boat's identity to the own-ship
/// layer (<see cref="GlMapLayers"/>). A pure forwarder: the state is
/// recorded around every engine (<see cref="StateRecordingAis"/>).
/// </summary>
public sealed class GlAis(GlMapLayerRoute layers) : IMapAisJs
{
    private GlMapLayers L => layers.Current;

    public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update) => L.Ais.UpdateAisTargetsAsync(update);
    public Task SetAtonsAsync(AtonPayload[] atons) => L.Aton.SetAtonsAsync(atons);
    public Task SetAtonsVisibleAsync(bool visible) => L.Aton.SetAtonsVisibleAsync(visible);

    public Task SetAisLabelsVisibleAsync(bool visible) =>
        L.Ais.SetAisLabelsVisibleAsync(visible);

    public Task SetOwnMmsiAsync(string mmsi) =>
        L.OwnShip.SetOwnMmsiAsync(mmsi);

    public Task SetOwnCallsignAsync(string callsign) =>
        L.OwnShip.SetOwnCallsignAsync(callsign);

    public Task SetHarborModeAsync(bool enabled) =>
        L.Ais.SetHarborModeAsync(enabled);

    public Task<bool> FocusVesselAsync(string context) => L.Ais.FocusVesselAsync(context);
}
