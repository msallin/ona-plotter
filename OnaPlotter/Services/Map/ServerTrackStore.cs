using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Map;

/// <summary>What a kept track is an answer to.</summary>
/// <param name="Server">The address of the server it came from.</param>
/// <param name="Duration">The window, a choice of the helm's.</param>
/// <param name="Resolution">The time between two points, likewise.</param>
public readonly record struct ServerTrackKey(string Server, string Duration, string Resolution);

/// <summary>A question for points of the opened track.</summary>
/// <param name="Number">Counts the questions of all visits.</param>
/// <param name="At">When it was asked, by this device's clock.</param>
/// <param name="LinkAttempt">The link then
/// (<see cref="ISignalkClient.LinkAttempt"/>).</param>
public readonly record struct TrackQuestion(int Number, DateTimeOffset At, int LinkAttempt);

/// <summary>
/// The points of the server's track at the chosen resolution, kept between
/// the visits of the Map page (<see cref="ServerTrackController"/>), so that
/// only their new end is asked for. It holds one track: that of the key
/// opened last.
/// <para>The first answer may be incomplete: until the default history
/// provider has started, the server answers from another one, which may hold
/// hours instead of days. So the whole window is asked for again now and then
/// (<see cref="WholeIsDue"/>).</para>
/// </summary>
public sealed class ServerTrackStore(ISignalKBaseUrl server, ISignalkClient link, TimeProvider time)
{
    /// <summary>How long the last read of the whole window counts.</summary>
    internal static readonly TimeSpan WholeReadAge = TimeSpan.FromDays(1);

    private ServerTrackKey _key;
    private TrackPoint[] _points = [];
    private int _asked;
    // The last question for the whole window that was answered.
    private TrackQuestion? _whole;

    /// <summary>The key of a window of the present server.</summary>
    public ServerTrackKey KeyOf(string duration, string resolution) => new(server.BaseUrl, duration, resolution);

    /// <summary>Whether the whole window has to be read, not only its end: it
    /// never was, or was on another link (the server may have restarted), or a
    /// day ago, or <see cref="Distrust"/> was called since.</summary>
    public bool WholeIsDue =>
        _whole is not { } read || read.LinkAttempt != link.LinkAttempt || (time.GetUtcNow() - read.At).Duration() >= WholeReadAge;

    /// <summary>A question for points of the key opened last, asked
    /// now.</summary>
    public TrackQuestion Ask() => new(++_asked, time.GetUtcNow(), link.LinkAttempt);

    /// <summary>The kept points may lack some of the window. They stay until
    /// it is read whole.</summary>
    public void Distrust() => _whole = null;

    /// <summary>The kept points of <paramref name="key"/>, oldest first;
    /// those of any other are given up.</summary>
    public TrackPoint[] Open(ServerTrackKey key)
    {
        if (key != _key) (_key, _points, _whole) = (key, [], null);
        return _points;
    }

    /// <summary>Keeps the track an answer made, unless another question was
    /// asked since, by this visit or a later one: it may be for another key,
    /// and its answer is the newer one.</summary>
    /// <param name="question">What was asked.</param>
    /// <param name="points">The track, oldest first.</param>
    /// <param name="whole">Whether the question was for the whole
    /// window.</param>
    public void Keep(TrackQuestion question, TrackPoint[] points, bool whole)
    {
        if (question.Number != _asked) return;
        _points = points;
        if (whole) _whole = question;
    }
}
