using OnaPlotter.Engine.Facades;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Radar;

/// <summary>
/// Hands the page's frame to the radar before the own-ship layer draws it:
/// the fix (none while it is stale) and the true heading. A frame without
/// a position changes nothing. Every other call goes to the layer behind
/// it.
/// </summary>
public sealed class RadarFrameTap(GlRadarLayer radar, IOwnShipLayer inner) : IOwnShipLayer
{
    /// <summary>The own-ship layer behind the tap.</summary>
    public IOwnShipLayer Inner => inner;

    public void ApplyFrame(FramePayload frame)
    {
        if (frame.Pos is { } pos)
            radar.SetBoat(pos.PositionStale ? null : pos.Lat, pos.PositionStale ? null : pos.Lon, pos.HeadingTrueRad);
        inner.ApplyFrame(frame);
    }

    public void SetShipLinesVisible(bool enabled) => inner.SetShipLinesVisible(enabled);
    public void SetDistanceRings(bool enabled, double baseNm, int count) => inner.SetDistanceRings(enabled, baseNm, count);
    public void SetCogVectorMinutes(double minutes) => inner.SetCogVectorMinutes(minutes);
    public void ClearCourseLine() => inner.ClearCourseLine();
    public void SetOwnMmsi(string mmsi) => inner.SetOwnMmsi(mmsi);
    public void SetOwnCallsign(string callsign) => inner.SetOwnCallsign(callsign);
}
