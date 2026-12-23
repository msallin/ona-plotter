namespace OnaPlotter.Engine.Layers;

/// <summary>
/// A layer that draws from the own boat's position: the MOB line
/// (<see cref="WaypointLayer"/>), the own side of an AIS CPA overlay
/// (<see cref="Ais.GlAisLayer"/>), the anchor's rode line
/// (<see cref="Anchor.AnchorLayer"/>) and the ruler's points on the boat
/// (<see cref="Editing.EditLayer"/>). The own-ship layer (<see cref="OwnShip.OwnShipLayer"/>) feeds every listener
/// the fix of each frame that carries a fresh one, and null for a stale one:
/// nothing starts at a stale fix but the faded boat (stricter than the
/// Leaflet chart's <c>updatePosition</c>).
/// </summary>
public interface IOwnPositionListener
{
    /// <summary>The own boat's fix; null (no fix) takes off what starts at
    /// the boat. An unchanged fix must cost nothing and allocate nothing.</summary>
    void SetBoatPosition(double? lat, double? lon);
}
