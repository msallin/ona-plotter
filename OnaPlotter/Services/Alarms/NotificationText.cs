using OnaPlotter.Models;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// What a server notification is called: the banner title, a message where
/// the server sent none, the local rule its path stands for, and vessel URNs
/// made readable.
/// </summary>
internal static class NotificationText
{
    /// <summary>Maps a SignalK notification path to a short banner
    /// title and a human-readable default message. Examples:
    /// <list type="bullet">
    /// <item>notifications.environment.depth.belowTransducer -> ("DEPTH", "below transducer")</item>
    /// <item>notifications.navigation.anchor.position -> ("ANCHOR", "position")</item>
    /// <item>notifications.environment.wind.shift -> ("WIND", "shift")</item>
    /// <item>notifications.mob -> ("MOB", "Man overboard")</item>
    /// <item>notifications.foo.bar.baz -> ("BAZ", "foo bar baz")</item>
    /// </list>
    /// Unknown prefixes degrade gracefully: leaf-segment uppercased
    /// becomes the title, the trailing path (with dots replaced and
    /// camelCase split) becomes the default message. The helm always
    /// gets SOMETHING informative even when a brand-new plugin shows
    /// up. Used as the FALLBACK when the upstream notification didn't
    /// include a <c>message</c> field; an OnaPlotter-published alarm
    /// almost always carries a richer message ("TWD shifted 60° in
    /// 30 min") that wins via the !string.IsNullOrEmpty check at the
    /// call site. See <see cref="DeriveTitle"/> for the title-only
    /// variant used on the typical (message-present) path.</summary>
    internal static (string title, string defaultMessage) DeriveTitleAndDefault(string path)
    {
        path = NmeaAlerts.PathOf(path);
        var (title, humanisePrefix, hardcodedDefault) = MatchKnownPath(path);
        return (title, hardcodedDefault ?? HumaniseTail(StripNotificationsPrefix(path), humanisePrefix));
    }

    /// <summary>Title-only variant for the hot path where the upstream
    /// notification already carries a <c>message</c>; skips the
    /// <see cref="HumaniseTail"/> StringBuilder build that the default-
    /// message branch needs. Same matching semantics as
    /// <see cref="DeriveTitleAndDefault"/>.</summary>
    internal static string DeriveTitle(string path) => MatchKnownPath(path).Title;

    /// <summary>Alarm identity for a server notification path. Paths
    /// that correspond to a local rule carry that rule's id so its
    /// Settings toggle and UI affordances apply to both sources;
    /// everything else is <see cref="AlarmRuleId.ServerNotification"/>.
    /// <para>Only the course-provider arrival family maps today.
    /// <c>notifications.environment.depth.*</c> and
    /// <c>notifications.security.collision.*</c> deliberately do NOT map
    /// to SHALLOW / CPA: those come from other plotters or server
    /// plugins with their own thresholds, and switching off the local
    /// rule must not silence a remote source.</para></summary>
    internal static AlarmRuleId DeriveRuleId(string path)
    {
        var tail = StripNotificationsPrefix(path);
        return tail.StartsWith("navigation.course.", StringComparison.Ordinal)
               || tail is "navigation.arrivalCircleEntered"
                   or "navigation.perpendicularPassed"
                   or "navigation.routeComplete"
            ? AlarmRuleId.Approach
            : AlarmRuleId.ServerNotification;
    }

    /// <summary>Strip the leading <c>notifications.</c> prefix when
    /// present so prefix matchers can work on the meaningful tail.</summary>
    private static string StripNotificationsPrefix(string path)
    {
        const string prefix = "notifications.";
        return path.StartsWith(prefix, StringComparison.Ordinal)
            ? path[prefix.Length..]
            : path;
    }

    /// <summary>Match a notification path against the known
    /// path-prefix table. Returns the banner title, the prefix to
    /// strip when humanising the default message, and a hardcoded
    /// default message (when one exists; otherwise <see cref="HumaniseTail"/>
    /// runs against the tail using <c>HumanisePrefix</c>).
    ///
    /// <para>Common plugins (anchor watch, MOB, depth, collision) get
    /// a recognised title so muscle memory carries from one chartplotter
    /// to the next. Unknown paths fall through to leaf-segment uppercased.</para>
    ///
    /// <para>Course-provider paths map to <see cref="AlarmRuleId.Approach"/>
    /// (see <see cref="DeriveRuleId"/>): the banner renders the "Next WP"
    /// button for that id and the APPROACH Settings toggle covers them.</para>
    ///
    /// <para>Row shape: rows with a <c>HardcodedDefault</c> ignore
    /// <c>HumanisePrefix</c> (empty string sentinel); rows with a null
    /// <c>HardcodedDefault</c> use <c>HumanisePrefix</c> to strip the
    /// matched prefix from the tail before humanising the rest.</para></summary>
    private static (string Title, string HumanisePrefix, string? HardcodedDefault) MatchKnownPath(string path)
    {
        var tail = StripNotificationsPrefix(path);
        if (tail.StartsWith("environment.depth.", StringComparison.Ordinal))
            return ("DEPTH", "environment.depth.", null);
        if (tail.StartsWith("navigation.anchor.", StringComparison.Ordinal))
            return ("ANCHOR", "navigation.anchor.", null);
        if (tail == "navigation.anchor")
            return ("ANCHOR", "", "anchor");
        if (tail.StartsWith("navigation.course.", StringComparison.Ordinal))
            return ("APPROACH", "navigation.course.", null);
        if (tail == "navigation.arrivalCircleEntered")
            return ("APPROACH", "", "arrival circle entered");
        if (tail == "navigation.perpendicularPassed")
            return ("APPROACH", "", "perpendicular passed");
        if (tail == "navigation.routeComplete")
            return ("APPROACH", "", "route complete");
        if (MobPath.Is(path))
            return ("MOB", "", "Man overboard");
        if (tail.StartsWith("security.collision", StringComparison.Ordinal))
            return ("COLLISION", "security.", null);
        if (tail.StartsWith("environment.wind.", StringComparison.Ordinal))
            return ("WIND", "environment.wind.", null);
        if (tail.StartsWith("environment.fire.", StringComparison.Ordinal))
            return ("FIRE", "environment.fire.", null);
        if (tail.StartsWith("environment.weather.", StringComparison.Ordinal))
            return ("WEATHER", "environment.weather.", null);
        if (tail.StartsWith("buddy.", StringComparison.Ordinal))
            return ("BUDDY", "buddy.", null);
        if (tail.StartsWith("nmea.", StringComparison.Ordinal))
            return (NmeaAlertTitle(tail), "nmea.", null);

        // Default: last path segment, uppercased. Reasonable banner
        // for any plugin we don't have a hard-coded mapping for.
        var lastDot = tail.LastIndexOf('.');
        var leaf = lastDot >= 0 ? tail[(lastDot + 1)..] : tail;
        return (leaf.ToUpperInvariant(), "", null);
    }

    /// <summary>The category of an NMEA 2000 alert, as its path ends in a
    /// number that tells the helm nothing.
    /// <code>
    /// nmea.alarm.technical.20.8196 -> TECHNICAL
    /// nmea.alarm..20.8196          -> NMEA 2000 (the device gave none)
    /// </code></summary>
    private static string NmeaAlertTitle(ReadOnlySpan<char> tail)
    {
        Span<Range> parts = stackalloc Range[4];
        var category = tail.Split(parts, '.') > 2 ? tail[parts[2]] : default;
        bool isWord = !category.IsEmpty;
        foreach (char c in category) isWord &= char.IsLetter(c);
        return isWord ? category.ToString().ToUpperInvariant() : "NMEA 2000";
    }

    /// <summary>Turn a SignalK path tail into a helm-readable phrase.
    /// Drops the matched prefix, replaces dots with spaces, and
    /// inserts a space before each capital letter so camelCase reads
    /// as words. <c>environment.wind.shift</c> with prefix
    /// <c>environment.wind.</c> -&gt; <c>shift</c>.
    /// <c>environment.depth.belowTransducer</c> with prefix
    /// <c>environment.depth.</c> -&gt; <c>below transducer</c>.</summary>
    private static string HumaniseTail(string tail, string matchedPrefix)
    {
        var rest = tail.AsSpan(matchedPrefix.Length);
        var sb = new System.Text.StringBuilder(rest.Length + 4);
        for (int i = 0; i < rest.Length; i++)
        {
            char c = rest[i];
            if (c == '.')
            {
                sb.Append(' ');
            }
            else if (i > 0 && char.IsUpper(c) && !char.IsUpper(rest[i - 1]))
            {
                // camelCase boundary: insert a space so "belowTransducer"
                // reads as "below transducer". A run of caps ("MMSI") is an
                // acronym: it stays glued and keeps its capitals.
                sb.Append(' ');
                bool isAcronym = i + 1 < rest.Length && char.IsUpper(rest[i + 1]);
                sb.Append(isAcronym ? c : char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>Rewrite SignalK vessel-context URN fragments in a
    /// banner-bound message to a helm-readable "MMSI &lt;digits&gt;"
    /// form. The publisher path-sanitiser turns
    /// <c>vessels.urn:mrn:imo:mmsi:338546948</c> into
    /// <c>urn_mrn_imo_mmsi_338546948</c> so the suffix can't extend
    /// the notifications path namespace; that sanitisation also
    /// shows up in the humanised default message ("collision
    /// urn_mrn_imo_mmsi_338546948") and sometimes in upstream
    /// publisher messages too. The accepted shapes here cover both:
    ///   - <c>urn_mrn_imo_mmsi_NNN</c> (sanitised path tail)
    ///   - <c>urn:mrn:imo:mmsi:NNN</c> (raw context, in case a
    ///     publisher emits the message body with the original colons)
    /// In each case the URN fragment is replaced by <c>MMSI NNN</c>.
    /// Falls through unchanged when no MMSI fragment is present so
    /// non-vessel notifications (depth, anchor, MOB) don't get
    /// rewritten. No regex - a hand-rolled scan keeps the WASM
    /// startup cost down and the matching narrow.</summary>
    internal static string SanitiseUrnMmsi(string message)
    {
        // Fast pre-check: bail without an allocation when the message
        // doesn't even contain "mmsi". The common-case banner (depth,
        // anchor, MOB) skips the rebuild entirely.
        if (!message.Contains("mmsi", StringComparison.OrdinalIgnoreCase)) return message;

        const string urn = "urn:mrn:imo:mmsi:";
        // Of the same length, so what is found in it stands at the same place
        // in the message.
        string colons = message.Replace('_', ':');
        var sb = new System.Text.StringBuilder(message.Length);
        int done = 0;
        for (int at; (at = colons.IndexOf(urn, done, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            int digits = at + urn.Length, end = digits;
            while (end < message.Length && char.IsDigit(message[end])) end++;
            sb.Append(message, done, at - done);
            // Without a number it stays as it is.
            if (end == digits) sb.Append(message, at, urn.Length);
            else sb.Append("MMSI ").Append(message, digits, end - digits);
            done = end;
        }
        return sb.Append(message, done, message.Length - done).ToString();
    }
}
