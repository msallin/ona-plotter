namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// The key of something drawn for the target in a slot: the slot's
/// generation in the high 32 bits, then the slot and a 2-bit kind, so a key
/// never names the next vessel to take the slot.
/// Example: slot 5, generation 2, kind 1 gives 0x2_0000_0015.
/// </summary>
internal static class AisSlotKey
{
    private const int KindBits = 2;
    private const long KindMask = (1 << KindBits) - 1;

    public static long Of(int slot, int generation, int kind) =>
        ((long)generation << 32) | (uint)((slot << KindBits) | kind);

    /// <summary>The slot and kind a key names, or false when that vessel
    /// has left. The kind is whatever the key holds: the caller knows which
    /// ones it gave out.</summary>
    public static bool TryResolve(AisScene scene, long key, out int slot, out int kind)
    {
        slot = (int)((uint)key >> KindBits);
        kind = (int)(key & KindMask);
        return scene.IsLive(slot) && scene.Generation(slot) == (int)(key >> 32);
    }
}
