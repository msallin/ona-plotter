using System.Text;
using System.Text.Json;

namespace OnaPlotter.Utilities;

/// <summary>
/// Hands out one string for a JSON text that comes again and again, such as a
/// delta's context or path, so that a repeated read seldom allocates.
/// <code>
/// "navigation.position"   -> a new string, kept
/// "navigation.position"   -> the same string
/// "Bj\u00f8rn", 200 chars -> a new string each time, not kept
/// </code>
/// A table of 1024 slots, indexed by a hash of the UTF-8 bytes: a text that
/// lands on a taken slot replaces it, so what is held stays bounded whatever
/// the server sends. The hash is seeded per process, as the server chooses the
/// texts. Only ASCII up to 128 bytes, written without escapes, is kept.
///
/// <para>Safe to read from several threads: a slot is one reference, read once
/// into a local, and strings are immutable, so a race costs a hit and never
/// gives a wrong text.</para>
/// </summary>
public sealed class KnownTexts
{
    private const int Slots = 1024; // a power of two
    private const int MaxBytes = 128;

    private readonly string?[] _slots = new string?[Slots];

    /// <summary><see cref="JsonElementExtensions.TextOrNull(ref Utf8JsonReader)"/>,
    /// from the table: null for JSON null, a token of another type and what is
    /// no text. The reader stays on its token.</summary>
    public string? Read(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String || reader.ValueIsEscaped
            || reader.HasValueSequence || reader.ValueSpan.Length > MaxBytes)
        {
            return reader.TextOrNull();
        }

        var utf8 = reader.ValueSpan;
        var hash = new HashCode();
        hash.AddBytes(utf8);
        ref var slot = ref _slots[hash.ToHashCode() & (Slots - 1)];

        var known = slot;
        // The whole text, never the hash alone; false for anything not ASCII.
        if (known is not null && Ascii.Equals(utf8, known)) return known;

        var text = reader.TextOrNull();
        if (text is not null && Ascii.IsValid(utf8)) slot = text;
        return text;
    }
}
