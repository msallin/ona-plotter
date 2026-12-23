namespace OnaPlotter.Engine.Layers;

/// <summary>What a pin of <see cref="WaypointLayer"/> is drawn as.</summary>
internal enum PinKind
{
    /// <summary>A saved waypoint.</summary>
    Waypoint = 0,
    /// <summary>A MOB whose alarm is over: history on the chart.</summary>
    ClearedMob = 1,
    /// <summary>A MOB whose alarm stands: someone is in the water.</summary>
    ActiveMob = 2,
}

/// <summary>One waypoint as <see cref="WaypointLayer"/> draws it.</summary>
internal sealed class WaypointPin(string id, long key)
{
    public readonly string Id = id;

    /// <summary>Unique and never reused: a pin removed and added again is a
    /// new one, with new label keys.</summary>
    public readonly long Key = key;

    public PinKind Kind;

    /// <summary>Its place in the list of its kind (swap-removal).</summary>
    public int Index;

    public double Lat, Lon;

    /// <summary>The world point, X in [0, 1).</summary>
    public WorldPoint World;

    /// <summary>The copy of <see cref="World"/> the camera shows
    /// (<see cref="Map.Geometry.WorldWrap.NearView"/>).</summary>
    public WorldPoint Drawn;

    public string Name = "";

    /// <summary>When the page says it was made (ISO 8601), as it gave it.</summary>
    public string? CreatedAtIso;

    // An active MOB's labels (MobText).
    public DateTimeOffset RaisedAt;
    public string Clock = "", Position = "", PinText = "", LineText = "";
    public long ShownSeconds;
}

/// <summary>A waypoint as <see cref="WaypointLayer"/> draws it now: what its
/// popup and tooltip show. Equal while nothing of it changed.</summary>
/// <param name="Key">The pin's key, which a hit on it names; a pin removed
/// and added again is a new key.</param>
/// <param name="CreatedAtIso">The page's creation time, as it gave it.</param>
/// <param name="RaisedAt">An active MOB's raise time; default otherwise.</param>
public readonly record struct WaypointInfo(long Key, string Id, string Name, double Lat, double Lon,
    string? CreatedAtIso, bool IsMob, bool IsActive, DateTimeOffset RaisedAt);
