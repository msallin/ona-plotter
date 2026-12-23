using OnaPlotter.Engine.Map.Ais;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>Which drawn part of a target a hit landed on. Every part opens
/// the same target (<c>aisLayer.js</c>: a tap on either cross or on the
/// closest-approach segment opens the target's popup).</summary>
public enum AisHitPart : byte
{
    /// <summary>The marker: chevron, radar triangle or beacon bullseye.</summary>
    Marker = 0,
    /// <summary>A cross at either closest-approach point.</summary>
    Cross = 1,
    /// <summary>The closest-approach segment between the two crosses.</summary>
    Segment = 2,
}

/// <summary>
/// The <see cref="Map.HitTarget.Key"/> of an AIS hit: the vessel's slot
/// generation in the high 32 bits, then its slot and the part, so a key
/// never names the next vessel to take the slot.
/// </summary>
internal static class AisHitKey
{
    private const int PartBits = 2;
    private const long PartMask = (1 << PartBits) - 1;

    public static long Of(int slot, int generation, AisHitPart part) =>
        ((long)generation << 32) | (uint)((slot << PartBits) | (int)part);

    /// <summary>The live slot and part a key names, or false when that
    /// vessel has left.</summary>
    public static bool TryResolve(AisScene scene, long key, out int slot, out AisHitPart part)
    {
        slot = (int)((uint)key >> PartBits);
        part = (AisHitPart)(key & PartMask);
        return part <= AisHitPart.Segment && scene.IsLive(slot) && scene.Generation(slot) == (int)(key >> 32);
    }
}
