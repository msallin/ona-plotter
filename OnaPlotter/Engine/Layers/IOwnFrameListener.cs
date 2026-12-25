using OnaPlotter.Engine.Facades;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// A layer that reads the page's per-tick frame beside the own-ship layer
/// (<see cref="OwnShip.OwnShipLayer"/>), which hands every frame to its
/// listeners, in their order, before it draws the boat: the ruler's north
/// (<see cref="Editing.EditLayer"/>), the view's follow and orientation
/// (<see cref="ViewLayer"/>) and the radar's boat
/// (<see cref="Radar.GlRadarLayer"/>). What needs only the own fix is an
/// <see cref="IOwnPositionListener"/>.
/// </summary>
public interface IOwnFrameListener
{
    void ApplyFrame(FramePayload frame);
}
