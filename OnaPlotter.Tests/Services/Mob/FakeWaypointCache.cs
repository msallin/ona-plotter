using OnaPlotter.Models;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>The page's waypoint cache, without the resource subsystem.</summary>
internal sealed class FakeWaypointCache : IWaypointCache
{
    private readonly List<SignalkWaypoint> _items = [];
    public IReadOnlyList<SignalkWaypoint> Waypoints => _items;
    public SignalkWaypoint? GetWaypoint(string id) => _items.Find(w => w.Id == id);

    /// <summary>What the app put into the cache itself, in order.</summary>
    public List<SignalkWaypoint> AppliedLocal { get; } = [];

    /// <summary>Pins shown on the page's word alone, which stay until the
    /// server has confirmed them once.</summary>
    public HashSet<string> Unconfirmed { get; } = [];

    /// <summary>Told of every change, as the chart is.</summary>
    public Action? Changed { get; init; }

    public void ApplyLocal(SignalkWaypoint wp)
    {
        AppliedLocal.Add(wp);
        if (GetWaypoint(wp.Id) is null) Unconfirmed.Add(wp.Id);
        Put(wp);
    }

    public void ConfirmLocal(string id) => Unconfirmed.Remove(id);

    /// <summary>The server sends its version of these.</summary>
    public void Load(IEnumerable<SignalkWaypoint> pins)
    {
        foreach (var pin in pins)
        {
            Unconfirmed.Remove(pin.Id);
            Put(pin);
        }
    }

    private void Put(SignalkWaypoint wp)
    {
        _items.RemoveAll(w => w.Id == wp.Id);
        _items.Add(wp);
        Changed?.Invoke();
    }
}
