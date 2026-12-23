namespace OnaPlotter.Engine.Map.Labels;

/// <summary>
/// The last few texts a layer formatted for a label, so a text that comes
/// back (a figure flipping between two values, 1.0nm and 1.1nm) is the
/// string it was before: <see cref="Get"/> allocates only for a text none
/// of them holds. Kept most recently used first: a hit moves to the front,
/// and a new text pushes the least recently used out. Allocation free on a
/// hit. Not thread safe; the frame loop owns it.
/// </summary>
internal sealed class RecentTexts
{
    /// <summary>Texts kept: enough for a value that wanders over a few
    /// steps, few enough that a miss costs a handful of compares.</summary>
    public const int DefaultCapacity = 8;

    private readonly string?[] _texts;

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is below 1.</exception>
    public RecentTexts(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _texts = new string?[capacity];
    }

    /// <summary>The string for <paramref name="text"/>: a kept one equal to
    /// it, else a new one, kept in place of the least recently used. Empty
    /// for an empty text.</summary>
    public string Get(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return "";
        int at = _texts.Length - 1;
        string? found = null;
        for (int i = 0; i < _texts.Length; i++)
        {
            if (_texts[i] is { } kept && text.SequenceEqual(kept))
            {
                found = kept;
                at = i;
                break;
            }
        }
        found ??= new string(text);
        // To the front: the ones before it move back one.
        Array.Copy(_texts, 0, _texts, 1, at);
        _texts[0] = found;
        return found;
    }
}
