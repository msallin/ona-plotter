namespace OnaPlotter.Services.Resources;

using OnaPlotter.Models;

/// <summary>
/// The waypoints of <see cref="ResourceStore"/> as the MOB pins need them:
/// look one up, show one at once, confirm it. Lets their tests do without
/// the whole resource subsystem.
/// </summary>
public interface IWaypointCache
{
    /// <summary>All waypoints now in the cache, in no particular
    /// order.</summary>
    IReadOnlyList<SignalkWaypoint> Waypoints { get; }

    /// <summary>The waypoint with this id, null when the cache has
    /// none.</summary>
    SignalkWaypoint? GetWaypoint(string id);

    /// <summary>Puts the app's own version of a waypoint into the cache, as
    /// if the server had sent it: the chart draws it at once, with or
    /// without a link. The server's version replaces it when it arrives.
    /// The same content again changes nothing.</summary>
    void ApplyLocal(SignalkWaypoint wp);

    /// <summary>The server took the app's own version of the waypoint. Until
    /// then one it does not list stays all the same, so a MOB raised without
    /// a link is not lost to the first list read after it.</summary>
    void ConfirmLocal(string id);
}
