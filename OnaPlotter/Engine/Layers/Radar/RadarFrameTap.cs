using OnaPlotter.Engine.Facades;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Radar;

/// <summary>
/// Hands the page's frame to the radar before the own-ship layer draws it:
/// the fix (none while it is stale) and the true heading, what Leaflet's
/// <c>updatePosition</c> gives <c>setBoatState</c>. A frame without a
/// position changes nothing, as on Leaflet. Every other call goes to the
/// layer behind it.
/// </summary>
public sealed class RadarFrameTap(GlRadarLayer radar, IOwnShipLayer inner) : IOwnShipLayer
{
    /// <summary>The own-ship layer behind the tap.</summary>
    public IOwnShipLayer Inner => inner;

    public Task ApplyFrameAsync(object frame)
    {
        if (frame is FramePayload { Pos: { } pos })
            radar.SetBoat(pos.PositionStale ? null : pos.Lat, pos.PositionStale ? null : pos.Lon, pos.HeadingTrueRad);
        return inner.ApplyFrameAsync(frame);
    }

    public Task ClearLaylinesAsync() => inner.ClearLaylinesAsync();
    public Task SetShipLinesVisibleAsync(bool enabled) => inner.SetShipLinesVisibleAsync(enabled);
    public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count) => inner.SetDistanceRingsAsync(enabled, baseNm, count);
    public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes) => inner.SetCogVectorMinutesAsync(ownMinutes, aisMinutes);
    public Task ClearCourseLineAsync() => inner.ClearCourseLineAsync();
    public Task SetOwnMmsiAsync(string mmsi) => inner.SetOwnMmsiAsync(mmsi);
    public Task SetOwnCallsignAsync(string callsign) => inner.SetOwnCallsignAsync(callsign);
    public Task RefreshPaletteAsync() => inner.RefreshPaletteAsync();
}
