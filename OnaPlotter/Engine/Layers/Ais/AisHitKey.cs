using OnaPlotter.Engine.Map.Ais;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>Which drawn part of a target a hit landed on. Every part opens
/// the same target (a tap on either cross or on the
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

/// <summary>The <see cref="Map.HitTarget.Key"/> of an AIS hit: an
/// <see cref="AisSlotKey"/> whose kind is the part.</summary>
internal static class AisHitKey
{
    public static long Of(int slot, int generation, AisHitPart part) => AisSlotKey.Of(slot, generation, (int)part);

    /// <summary>The live slot and part a key names, or false when that
    /// vessel has left.</summary>
    public static bool TryResolve(AisScene scene, long key, out int slot, out AisHitPart part)
    {
        bool live = AisSlotKey.TryResolve(scene, key, out slot, out int kind);
        part = (AisHitPart)kind;
        return live && part <= AisHitPart.Segment;
    }
}
