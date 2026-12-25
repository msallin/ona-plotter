using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The Map page's live <see cref="MapSession"/>, for components outside
/// the page (the topbar zoom and search) that act on the chart. Null
/// while no Map page has a map.
/// </summary>
public interface IMapSessionHolder
{
    MapSession? Current { get; }
}

/// <summary>
/// <see cref="IMapSessionHolder"/> written by <see cref="MapEngineFactory.Publish"/>
/// and <see cref="MapSession.MarkDisposed"/> (withdraw).
/// A withdraw only clears the session it names, so a page going away
/// after the next page published cannot blank the new map.
/// </summary>
public sealed class MapSessionHolder : IMapSessionHolder
{
    public MapSession? Current { get; private set; }

    public void Publish(MapSession session) => Current = session;

    public void Withdraw(MapSession session)
    {
        if (ReferenceEquals(Current, session)) Current = null;
    }
}
