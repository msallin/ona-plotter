namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Decides whether an alarm shows where aboard it comes from. A place its
/// message names already is not said twice.
/// <code>
/// "Highwater",               "Engine Room" -> Engine Room
/// "Highwater, engine room",  "Engine Room" -> null
/// "Highwater",               "ER"          -> ER (inside a word is not named)
/// "Bilge pump (Main) on",    "(Main)"      -> null
/// </code>
/// </summary>
public static class AlarmPlace
{
    /// <summary>The place to show beside <paramref name="message"/>:
    /// <paramref name="location"/>, or null when there is none or the
    /// message has it as whole words, in any case.</summary>
    public static string? For(string message, string? location) =>
        string.IsNullOrEmpty(location) || Names(message, location) ? null : location;

    private static bool Names(ReadOnlySpan<char> message, ReadOnlySpan<char> place)
    {
        for (int from = 0; from < message.Length; from++)
        {
            int at = message[from..].IndexOf(place, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return false;
            from += at;
            int end = from + place.Length;
            if (!(from > 0 && AreOneWord(message[from - 1], place[0]))
                && !(end < message.Length && AreOneWord(place[^1], message[end])))
            {
                return true;
            }
        }
        return false;
    }

    private static bool AreOneWord(char left, char right) => char.IsLetterOrDigit(left) && char.IsLetterOrDigit(right);
}
