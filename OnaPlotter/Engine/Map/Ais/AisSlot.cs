using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// Where a vessel of an <see cref="AisScene"/> is drawn, and what of it: the
/// values its payload gives in another form, worked out once as it arrives.
/// Points are in world units (X in 0..1, not unwrapped), and null where
/// there is nothing to draw.
/// </summary>
public readonly record struct AisSlot
{
    public WorldPoint Position { get; init; }

    /// <summary>Marker rotation in radians (COG, else heading), NaN for a
    /// marker that is not rotated (distress beacons, targets with
    /// neither).</summary>
    public double Rotation { get; init; }

    /// <summary>Marker opacity 0..1 (1 for a fresh target).</summary>
    public float Opacity { get; init; }

    /// <summary>End of the COG vector.</summary>
    public WorldPoint? VectorEnd { get; init; }

    /// <summary>Closing-encounter overlay drawn: red for
    /// <see cref="AisCpaOverlay.Alarm"/>, amber for
    /// <see cref="AisCpaOverlay.Warn"/>. None without a
    /// <see cref="CpaPoint"/>, whatever the payload's CPA band.</summary>
    public AisCpaOverlay CpaOverlay { get; init; }

    /// <summary>The vessel's position at TCPA; null exactly where
    /// <see cref="CpaOverlay"/> is <see cref="AisCpaOverlay.None"/>.</summary>
    public WorldPoint? CpaPoint { get; init; }

    /// <summary>The own ship's position at the same TCPA; without it the
    /// overlay draws the target side only. Null without a
    /// <see cref="CpaPoint"/>.</summary>
    public WorldPoint? OwnCpaPoint { get; init; }
}
