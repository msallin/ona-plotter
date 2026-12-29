using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Map;

/// <summary>What a kept track is an answer to.</summary>
/// <param name="Server">The address of the server it came from.</param>
/// <param name="Duration">The window, a choice of the helm's.</param>
/// <param name="Resolution">The time between two points, likewise.</param>
public readonly record struct ServerTrackKey(string Server, string Duration, string Resolution);

/// <summary>
/// The points of the server's track at the chosen resolution, kept between
/// the visits of the Map page (<see cref="ServerTrackController"/>), so that
/// only their new end is asked for. It holds one track: that of the key
/// opened last.
/// </summary>
public sealed class ServerTrackStore(ISignalKBaseUrl server)
{
    private ServerTrackKey _key;
    private TrackPoint[] _points = [];

    /// <summary>The key of a window of the present server.</summary>
    public ServerTrackKey KeyOf(string duration, string resolution) => new(server.BaseUrl, duration, resolution);

    /// <summary>The kept points of <paramref name="key"/>, oldest first;
    /// those of any other are given up.</summary>
    public TrackPoint[] Open(ServerTrackKey key)
    {
        if (key != _key) (_key, _points) = (key, []);
        return _points;
    }

    /// <summary>Keeps the points of an answer, unless another key was opened
    /// since it was asked for.</summary>
    public void Keep(ServerTrackKey key, TrackPoint[] points)
    {
        if (key == _key) _points = points;
    }
}
