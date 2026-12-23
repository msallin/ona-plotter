using OnaPlotter.Engine.Interop;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The chart page's attribution line on Engine A, the map chrome's
/// (<see cref="IGlBridge.SetAttribution"/>, <c>glChrome.js</c>), kept as
/// Leaflet's attribution control keeps it on the Leaflet chart (prefix off,
/// <c>leafletInterop.js</c>): each layer adds its credit when it goes on the
/// map and takes it off when it leaves; a credit shows while any layer holds
/// it; the credits are joined by <c>", "</c> in the order each was first
/// added, and a credit added again after it went keeps its first place.
/// The texts are trusted HTML (<c>AttributionSanitizer</c> has run in the
/// app). The line goes to the renderer only when its text changes. Not
/// thread safe.
/// </summary>
public sealed class MapAttribution
{
    /// <summary>Between credits, as Leaflet's control joins them.</summary>
    public const string Separator = ", ";

    private readonly IGlBridge _bridge;
    // Every credit ever added, in first-added order, with its holders.
    private readonly List<(string Text, int Count)> _credits = [];
    private string _shown = "";

    public MapAttribution(IGlBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
    }

    /// <summary>The line as last sent (tests).</summary>
    internal string Shown => _shown;

    /// <summary>A layer with <paramref name="html"/> as its credit went on
    /// the map; empty or null is no credit.</summary>
    public void Add(string? html)
    {
        if (string.IsNullOrEmpty(html)) return;
        int i = IndexOf(html);
        if (i < 0) _credits.Add((html, 1));
        else _credits[i] = (html, _credits[i].Count + 1);
        Publish();
    }

    /// <summary>A layer with <paramref name="html"/> as its credit left the
    /// map; a credit no layer holds is ignored.</summary>
    public void Remove(string? html)
    {
        if (string.IsNullOrEmpty(html)) return;
        int i = IndexOf(html);
        if (i < 0 || _credits[i].Count == 0) return;
        _credits[i] = (html, _credits[i].Count - 1);
        Publish();
    }

    /// <summary>A layer's credit changed from <paramref name="old"/> to
    /// <paramref name="next"/>: one line sent, at most. The new credit is
    /// counted before the old one goes, so a credit both share keeps its
    /// place.</summary>
    public void Replace(string? old, string? next)
    {
        if (string.Equals(old, next, StringComparison.Ordinal)) return;
        if (!string.IsNullOrEmpty(next))
        {
            int i = IndexOf(next);
            if (i < 0) _credits.Add((next, 1));
            else _credits[i] = (next, _credits[i].Count + 1);
        }
        if (!string.IsNullOrEmpty(old) && IndexOf(old) is var j and >= 0 && _credits[j].Count > 0)
            _credits[j] = (old, _credits[j].Count - 1);
        Publish();
    }

    private int IndexOf(string html)
    {
        for (int i = 0; i < _credits.Count; i++)
            if (string.Equals(_credits[i].Text, html, StringComparison.Ordinal)) return i;
        return -1;
    }

    private void Publish()
    {
        string line = string.Empty;
        bool first = true;
        foreach (var (text, count) in _credits)
        {
            if (count == 0) continue;
            line = first ? text : string.Concat(line, Separator, text);
            first = false;
        }
        if (string.Equals(line, _shown, StringComparison.Ordinal)) return;
        _shown = line;
        _bridge.SetAttribution(line);
    }
}
