namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// What changed on one vessel slot since the layer last took the
/// changes (<see cref="AisScene.TakeChanges"/>). A flag is set only when
/// a value actually changed, so a payload that repeats what the scene
/// holds sets nothing but <see cref="Payload"/>.
/// When adding a flag: set it in <c>AisScene.Update</c> where its values
/// are compared and written, and add it to
/// <see cref="AisSceneChangeExtensions.Everything"/> so a new vessel
/// carries it.
/// </summary>
[Flags]
public enum AisSceneChange : byte
{
    None = 0,
    /// <summary>A new vessel took the slot; every other flag is set too.</summary>
    Added = 1 << 0,
    /// <summary>Position, rotation or COG-vector end.</summary>
    Position = 1 << 1,
    /// <summary>Marker or vector tone, pulse, opacity, or an identity
    /// field the marker is drawn from (ship colour, SART category, MMSI,
    /// radar, glyph).</summary>
    Appearance = 1 << 2,
    /// <summary>Label visibility or the display name.</summary>
    Label = 1 << 3,
    /// <summary>CPA band, overlay, either CPA point, or the chip's text
    /// inputs (the title; CPA and TCPA while an overlay is drawn).</summary>
    Cpa = 1 << 4,
    /// <summary>Trail points; see <see cref="AisSlotChange.TrailChangedFrom"/>.</summary>
    Trail = 1 << 5,
    /// <summary>An update carried the vessel: its payload record (popup
    /// values the scene does not model) is new, though it may say what
    /// the old one said.</summary>
    Payload = 1 << 6,
}

/// <summary>Helpers for <see cref="AisSceneChange"/>.</summary>
public static class AisSceneChangeExtensions
{
    /// <summary>The flags a newly added vessel carries.</summary>
    public const AisSceneChange Everything = AisSceneChange.Added | AisSceneChange.Position
        | AisSceneChange.Appearance | AisSceneChange.Label | AisSceneChange.Cpa
        | AisSceneChange.Trail | AisSceneChange.Payload;

    /// <summary>True when any of <paramref name="flags"/> is set.</summary>
    public static bool Has(this AisSceneChange change, AisSceneChange flags) => (change & flags) != 0;
}

/// <summary>One changed live slot.</summary>
/// <param name="Slot">The slot (see <see cref="AisScene"/>).</param>
/// <param name="What">What changed.</param>
/// <param name="TrailChangedFrom">The number of the first trail point that
/// may differ from what the layer last saw (<see cref="AisTrail"/>
/// numbering). A trim alone, or no trail change at all, leaves it at the
/// trail's end, since no held point changed; a replacement or a new
/// vessel gives 0. For a <see cref="ChunkedBatch"/> of line records where
/// record <c>k</c> is the segment from point <c>k</c> to point <c>k + 1</c>,
/// pass <see cref="AisTrail.First"/> as <c>first</c> and this minus one as
/// <c>changedFrom</c> (the segment into the first changed point changes
/// too).</param>
public readonly record struct AisSlotChange(int Slot, AisSceneChange What, long TrailChangedFrom);

/// <summary>A vessel that left the chart: the layer drops what it drew
/// for <paramref name="Slot"/>, which a later
/// <see cref="AisSceneChange.Added"/> may hand to another vessel.</summary>
public readonly record struct AisSlotRemoval(int Slot, string Context);

/// <summary>
/// The changes since the previous <see cref="AisScene.TakeChanges"/>.
/// Apply <see cref="Removed"/> first, then <see cref="Changed"/>: a slot
/// freed and reused in the same window appears in both, and a vessel
/// added and removed again in the same window appears in neither. Each
/// slot appears at most once per list. The spans are valid until the
/// next <see cref="AisScene.TakeChanges"/>.
/// </summary>
public readonly ref struct AisSceneChanges(ReadOnlySpan<AisSlotChange> changed, ReadOnlySpan<AisSlotRemoval> removed)
{
    /// <summary>Live slots that changed, in the order they first changed.</summary>
    public ReadOnlySpan<AisSlotChange> Changed { get; } = changed;

    /// <summary>Slots whose vessel the layer knew and that left.</summary>
    public ReadOnlySpan<AisSlotRemoval> Removed { get; } = removed;

    public bool IsEmpty => Changed.IsEmpty && Removed.IsEmpty;
}
